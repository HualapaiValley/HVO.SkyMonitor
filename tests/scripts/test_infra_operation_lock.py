import fcntl
import os
import selectors
import shutil
import signal
import stat
import subprocess
import sys
import unittest
from contextlib import contextmanager
from pathlib import Path


HELPER = Path(__file__).resolve().parents[2] / "scripts" / "infra:operation-lock"
LOCK_NAME = ".hvo-application-state.lock"
MARKER_NAME = ".hvo-application-state-restore.transaction"
TRANSACTION = "0123456789abcdef0123456789abcdef"
PENDING = (
    "An application-state restore transaction is pending; "
    "recover it with the revision that created it."
)
UNHELD = "Inherited application-state lock was not already held."
UNSAFE_LOCK = "Application-state lock is not a safe owned regular file."
UNSAFE_MARKER = "Restore transaction marker is not a safe owned regular file."
STOP_SIGNALS = (signal.SIGINT, signal.SIGTERM, signal.SIGHUP)

PREPARE = 'hvo_prepare_runtime_parent "$1"\n'
ACQUIRE = 'hvo_acquire_application_state_lock "$1"\n'
ACQUIRE_FAILURE = """
status=0
hvo_acquire_application_state_lock "$1" || status=$?
if [[ -e /proc/$BASHPID/fd/200 || -v HVO_APPLICATION_STATE_LOCK_FD ||
      -v HVO_APPLICATION_STATE_LOCK_IDENTITY ]]; then
    printf 'Leaked lock state in caller.\n'
fi
exit "$status"
"""
ACQUIRE_INHERITED = """
export HVO_APPLICATION_STATE_LOCK_FD=200
HVO_APPLICATION_STATE_LOCK_IDENTITY="${2:-$(stat -Lc '%d:%i' -- "/proc/$BASHPID/fd/200")}"
export HVO_APPLICATION_STATE_LOCK_IDENTITY
status=0
hvo_acquire_application_state_lock "$1" || status=$?
[[ -e /proc/$BASHPID/fd/200 ]] || printf 'Closed caller-owned descriptor.\n'
exit "$status"
"""
INHERIT = """
exec 200<>"$2"
if [[ -n "$3" ]]; then
    flock -n "$3" 200
fi
set -- "$1" "${4:-}"
""" + ACQUIRE_INHERITED


def control_file_metadata(path):
    info = path.lstat()
    # Reading the target of a hardlink can update the shared inode's access time.
    return (info.st_dev, info.st_ino, info.st_mode, info.st_nlink,
            info.st_uid, info.st_size, info.st_mtime_ns)


def reset_signals():
    for signum in STOP_SIGNALS:
        signal.signal(signum, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, STOP_SIGNALS)


class OperationLockTest(unittest.TestCase):
    def setUp(self):
        temp_root = Path(os.environ.get("TMPDIR") or "/tmp")
        created = subprocess.run(
            ["mktemp", "-d", "--", str(temp_root / "XXXXXX")],
            stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", check=True, timeout=5,
        )
        self.work = Path(created.stdout.removesuffix("\n")).resolve()
        self.addCleanup(self.remove_scratch)
        self.assertEqual(stat.S_IMODE(self.work.stat().st_mode), 0o700)
        self.runtime = self.work / "runtime"
        self.lock = self.work / LOCK_NAME
        self.marker = self.work / MARKER_NAME
        self.bin = self.work / "bin"
        self.env = {
            **os.environ,
            "LC_ALL": "C",
            "PATH": f"{self.bin}{os.pathsep}{os.environ.get('PATH', os.defpath)}",
            "CDPATH": str(self.work / "decoy"),
        }
        for key in (
            "BASH_ENV", "ENV", "HVO_APPLICATION_STATE_LOCK_FD", "HVO_APPLICATION_STATE_LOCK_IDENTITY",
            "HVO_APPLICATION_LOCK_PATH", "HVO_APPLICATION_LOCK_WAS_INHERITED",
            "HVO_RESTORE_MARKER_PATH", "HVO_RESTORE_TRANSACTION_ID",
        ):
            self.env.pop(key, None)

    def remove_scratch(self):
        shutil.rmtree(self.work)
        self.assertFalse(os.path.lexists(self.work))

    def command(self, body, *args):
        script = 'set -euo pipefail\nIFS=:\nsource "$1"\nshift\n' + body
        return [
            "bash", "--noprofile", "--norc", "-c", script, "lock-contract",
            str(HELPER), *(str(arg) for arg in args),
        ]

    def run_bash(self, body, *args):
        return subprocess.run(
            self.command(body, *args), cwd=self.work, env=self.env,
            stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=5,
        )

    def assert_result(self, result, *, status=0, out="", error=""):
        self.assertEqual((result.returncode, result.stdout, result.stderr),
                         (status, out, f"{error}\n" if error else ""))

    def assert_absent(self, *paths):
        for path in paths:
            self.assertFalse(os.path.lexists(path), str(path))

    def assert_lock(self, *, contents="", mode=0o600):
        info = self.lock.lstat()
        self.assertTrue(stat.S_ISREG(info.st_mode))
        self.assertEqual((stat.S_IMODE(info.st_mode), info.st_uid, info.st_nlink),
                         (mode, os.geteuid(), 1))
        self.assertEqual(self.lock.read_text(), contents)
        return info.st_dev, info.st_ino

    def stub(self, name, body):
        real = shutil.which(name)
        self.assertIsNotNone(real, name)
        self.env["REAL_COMMAND"] = real
        self.bin.mkdir(mode=0o700, exist_ok=True)
        stub = self.bin / name
        stub.write_text("#!/usr/bin/env bash\nset -euo pipefail\n" + body)
        stub.chmod(0o700)
        return stub

    def test_helper_rejects_direct_execution(self):
        result = subprocess.run(
            [str(HELPER)], cwd=self.work, env=self.env,
            stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=5,
        )
        self.assert_result(result, status=1, error="Source this file; do not execute it.")
        self.assertEqual(list(self.work.iterdir()), [])

    def test_prepare_normalizes_path_and_creates_private_parent(self):
        (self.work / "detour").mkdir(mode=0o700)
        parent = self.work / "-state [*]\t\n"
        runtime = f"{self.work}//detour/../{parent.name}/./runtime///"
        result = self.run_bash(
            PREPARE + 'printf "%s\\n" "$HVO_APPLICATION_LOCK_PATH" "$HVO_RESTORE_MARKER_PATH"\n',
            runtime,
        )
        self.assert_result(result, out=f"{parent / LOCK_NAME}\n{parent / MARKER_NAME}\n")
        self.assertEqual(stat.S_IMODE(parent.stat().st_mode), 0o700)
        self.assertEqual(list(parent.iterdir()), [])

    def test_prepare_rejects_empty_relative_and_root_paths(self):
        for path in ("", "relative", "-relative", "/", "//", "/./", "/.."):
            with self.subTest(path=path):
                result = self.run_bash(PREPARE, path)
                self.assert_result(result, status=1, error="Refusing unsafe runtime data root.")
        self.assertEqual(list(self.work.iterdir()), [])

    def test_prepare_rejects_symlinks_and_non_directories(self):
        target = self.work / "target"
        target.mkdir(mode=0o700)
        sub = target / "sub"
        sub.mkdir(mode=0o700)
        link = self.work / "link"
        link.symlink_to(target)
        dangling = self.work / "dangling"
        dangling.symlink_to(self.work / "absent")
        regular = self.work / "regular"
        regular.write_text("untouched")
        self.runtime.mkdir(mode=0o700)
        (self.runtime / "cameraagent").symlink_to(target)
        dangling_runtime = self.work / "dangling-runtime"
        dangling_runtime.mkdir(mode=0o700)
        (dangling_runtime / "cameraagent").symlink_to(self.work / "absent")
        not_directory = "must be a nonsymlink real directory."
        for path, diagnostic in (
            (link / "runtime", "Refusing unsafe runtime parent."),
            (link / "missing" / "runtime", f"Runtime parent ancestor {not_directory}"),
            (link / "sub" / "runtime", "Refusing unsafe runtime parent."),
            (link / "sub" / "missing" / "runtime", f"Runtime parent ancestor {not_directory}"),
            (regular / "runtime", "Refusing unsafe runtime parent."),
            (regular / "missing" / "runtime", f"Runtime parent ancestor {not_directory}"),
            (f"{link}/", f"Runtime data root {not_directory}"),
            (dangling, f"Runtime data root {not_directory}"),
            (regular, f"Runtime data root {not_directory}"),
            (self.runtime, f"Application-state host parent {not_directory}"),
            (dangling_runtime, f"Application-state host parent {not_directory}"),
            (link / ".." / "new" / "runtime", "Refusing unsafe runtime data root."),
            (regular / ".." / "new" / "runtime", "Refusing unsafe runtime data root."),
        ):
            with self.subTest(path=path):
                self.assert_result(self.run_bash(ACQUIRE_FAILURE, path), status=1, error=diagnostic)
        self.assertEqual(regular.read_text(), "untouched")
        self.assertEqual(list(target.iterdir()), [sub])
        self.assertEqual(list(sub.iterdir()), [])
        self.assert_absent(self.lock, self.marker, self.work / "new", self.work / "absent")

    def test_rejects_group_or_world_writable_directories(self):
        parent = self.work / "parent"
        runtime = parent / "runtime"
        host = runtime / "cameraagent"
        for directory in (parent, runtime, host):
            directory.mkdir(mode=0o700)
        for path, boundary, label in (
            (parent, parent / "missing" / "runtime", "Runtime parent ancestor"),
            (parent, runtime, "Runtime parent"),
            (runtime, runtime, "Runtime data root"),
            (host, runtime, "Application-state host parent"),
        ):
            for mode in (0o720, 0o702):
                with self.subTest(label=label, mode=oct(mode)):
                    path.chmod(mode)
                    self.assert_result(
                        self.run_bash(ACQUIRE_FAILURE, boundary), status=1,
                        error=f"{label} must not be group- or world-writable.",
                    )
                    self.assertEqual(stat.S_IMODE(path.stat().st_mode), mode)
                    self.assert_absent(parent / LOCK_NAME, parent / MARKER_NAME, parent / "missing")
            path.chmod(0o700)

    def test_directory_metadata_failures_fail_closed(self):
        self.stub("stat", """
if [[ "$1" == -c && "$2" == "$FIELD" && "${@: -1}" == "$TARGET" ]]; then
    printf '%s\\n' "$VALUE"
    exit "$STATUS"
fi
exec "$REAL_COMMAND" "$@"
""")
        for label, relative, runtime in (
            ("Runtime parent ancestor", ".", "missing/runtime"),
            ("Runtime parent", ".", "runtime"),
            ("Runtime data root", "runtime", "runtime"),
            ("Application-state host parent", "runtime/cameraagent", "runtime"),
        ):
            for field, value, status, diagnostic in (
                ("%u", str(os.geteuid() + 1), "0", f"{label} must be owned by the current user."),
                ("%u", str(os.geteuid()), "7", f"{label} must be owned by the current user."),
                ("%a", "700", "7", f"Could not determine permissions for {label}."),
                ("%a", "888", "0", f"Could not determine permissions for {label}."),
                ("%a", "", "0", f"Could not determine permissions for {label}."),
            ):
                with self.subTest(label=label, field=field, value=value, status=status):
                    parent = self.work / f"{label} {field} {value} {status}"
                    directory = parent
                    directory.mkdir(mode=0o700)
                    for component in Path(relative).parts:
                        directory /= component
                        directory.mkdir(mode=0o700)
                    self.env.update(FIELD=field, TARGET=str(directory), VALUE=value, STATUS=status)
                    self.assert_result(
                        self.run_bash(ACQUIRE_FAILURE, parent / runtime), status=1, error=diagnostic,
                    )
                    self.assert_absent(
                        (parent / runtime).parent / LOCK_NAME,
                        (parent / runtime).parent / MARKER_NAME,
                        parent / "missing",
                    )

    def test_uid_failures_cannot_validate_directories_or_files(self):
        self.lock.touch(mode=0o600)
        self.stub("id", 'printf "%s\\n" "$VALUE"\nexit "$STATUS"\n')
        for value, status in ((str(os.geteuid()), "7"), ("", "0"), ("nonnumeric", "0")):
            with self.subTest(value=value, status=status):
                self.env.update(VALUE=value, STATUS=status)
                self.assert_result(
                    self.run_bash(ACQUIRE_FAILURE, self.runtime), status=1,
                    error="Could not determine the current user for application-state locking.",
                )
                self.assert_result(
                    self.run_bash('hvo_validate_regular_control_file "$1" "Application-state lock"\n',
                                  self.lock),
                    status=1, error=UNSAFE_LOCK,
                )
                self.assert_lock()

    def test_failed_install_cannot_report_success(self):
        parent = self.work / "parent"
        self.stub("install", '"$REAL_COMMAND" "$@"\nexit 7\n')
        self.assert_result(
            self.run_bash(ACQUIRE_FAILURE, parent / "runtime"), status=1,
            error="Runtime parent could not be created.",
        )
        self.assertEqual(list(parent.iterdir()), [])

    def test_stat_operands_follow_option_terminators(self):
        self.stub("stat", '[[ "$3" == -- ]] || exit 7\nexec "$REAL_COMMAND" "$@"\n')
        self.assert_result(self.run_bash(ACQUIRE, self.runtime))
        self.assert_result(self.run_bash(INHERIT, self.runtime, self.lock, "-x"))
        self.assert_lock()

    def test_acquire_publishes_paths_and_identity_from_subshell(self):
        self.env["LOCK"] = str(self.lock)
        self.stub("flock", """
[[ "$(stat -c '%a' -- "$LOCK")" == 600 ]]
exec "$REAL_COMMAND" "$@"
""")
        result = self.run_bash(
            '(\numask 000\n' + ACQUIRE
            + 'printf "%s\\n" "$HVO_APPLICATION_LOCK_PATH" "$HVO_RESTORE_MARKER_PATH"\n'
            'printf "%s\\n" "$HVO_APPLICATION_LOCK_WAS_INHERITED" '
            '"$HVO_APPLICATION_STATE_LOCK_FD" "$HVO_APPLICATION_STATE_LOCK_IDENTITY"\n)\n',
            self.runtime,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        info = self.lock.stat()
        self.assert_result(result, out=f"{self.lock}\n{self.marker}\nfalse\n200\n"
                                       f"{info.st_dev}:{info.st_ino}\n")
        self.assert_lock()
        self.assert_absent(self.runtime, self.marker)

    def test_reuses_stale_lock_without_changing_parent_or_file_contents(self):
        parent = self.work / "parent"
        parent.mkdir(mode=0o700)
        parent.chmod(0o755)
        self.lock = parent / LOCK_NAME
        self.lock.write_text("previous contents\n")
        self.lock.chmod(0o664)
        original = self.assert_lock(contents="previous contents\n", mode=0o664)
        self.stub("chmod", """
[[ "$1" == -- && "$2" == 0600 && "$3" == "/proc/$PPID/fd/200" ]]
exec "$REAL_COMMAND" "$@"
""")
        self.assert_result(self.run_bash(ACQUIRE, parent / "runtime"))
        self.assertEqual(self.assert_lock(contents="previous contents\n"), original)
        self.assertEqual(stat.S_IMODE(parent.stat().st_mode), 0o755)

    def test_unsafe_control_files_do_not_change(self):
        target = self.work / "target"
        target.write_text("untouched")
        for kind in ("symlink", "dangling", "hardlink", "directory", "fifo"):
            with self.subTest(kind=kind):
                parent = self.work / kind
                parent.mkdir(mode=0o700)
                lock = parent / LOCK_NAME
                diagnostic = UNSAFE_LOCK
                if kind in ("symlink", "dangling"):
                    lock.symlink_to(target if kind == "symlink" else self.work / "absent")
                    diagnostic = "Application-state lock must not be a symbolic link."
                elif kind == "hardlink":
                    lock.hardlink_to(target)
                elif kind == "directory":
                    lock.mkdir(mode=0o700)
                else:
                    os.mkfifo(lock, 0o600)
                original = lock.lstat()
                self.assert_result(
                    self.run_bash(ACQUIRE_FAILURE, parent / "runtime"), status=1, error=diagnostic,
                )
                self.assertEqual(lock.lstat(), original)
                self.assertEqual(target.read_text(), "untouched")
                self.assert_absent(parent / MARKER_NAME)

    def test_failed_control_file_stat_cannot_validate_its_output(self):
        self.lock.touch(mode=0o600)
        self.stub("stat", """
"$REAL_COMMAND" "$@"
if [[ "$1" == -c && "$2" == '%u:%h' ]]; then
    exit 7
fi
""")
        self.assert_result(
            self.run_bash(ACQUIRE_FAILURE, self.runtime), status=1, error=UNSAFE_LOCK,
        )
        self.assert_lock()

    def test_open_failure_does_not_recreate_a_removed_lock(self):
        self.lock.write_text("original")
        retired = self.work / "retired"
        self.env["RETIRED"] = str(retired)
        self.stub("stat", """
"$REAL_COMMAND" "$@"
if [[ "$1" == -c && "$2" == '%u:%h' ]]; then
    mv -- "${@: -1}" "$RETIRED"
fi
""")
        self.assert_result(
            self.run_bash(ACQUIRE_FAILURE, self.runtime), status=1,
            error="Application-state lock could not be opened.",
        )
        self.assert_absent(self.lock, self.marker)
        self.assertEqual(retired.read_text(), "original")

    def test_read_write_reopen_failure_closes_fd(self):
        self.lock.write_text("original")
        self.lock.chmod(0o400)
        if os.access(self.lock, os.W_OK, effective_ids=True):
            self.skipTest("The current user can write to a 0400 lock file.")
        original = self.assert_lock(contents="original", mode=0o400)
        self.assert_result(
            self.run_bash(ACQUIRE_FAILURE, self.runtime), status=1,
            error="Application-state lock could not be opened.",
        )
        self.assertEqual(self.assert_lock(contents="original", mode=0o400), original)
        self.assert_absent(self.marker)

    def test_descriptor_identity_query_failure_closes_fd(self):
        fake = self.stub("stat", """
"$REAL_COMMAND" "$@"
if [[ "$1" == -Lc && "$2" == '%d:%i' && "${@: -1}" == */fd/200 ]]; then
    exit 7
fi
""")
        self.assert_result(
            self.run_bash(ACQUIRE_FAILURE, self.runtime), status=1,
            error="Application-state lock changed while it was opened.",
        )
        original = self.assert_lock()
        fake.unlink()
        self.assert_result(self.run_bash(ACQUIRE, self.runtime))
        self.assertEqual(self.assert_lock(), original)

    def test_opened_descriptor_must_match_current_lock_file(self):
        self.lock.write_text("original")
        self.env.update(LOCK=str(self.lock), RETIRED=str(self.work / "retired"))
        self.stub("stat", """
"$REAL_COMMAND" "$@"
if [[ "$1" == -Lc && "$2" == '%d:%i' && "${@: -1}" == */fd/200 ]]; then
    mv -- "$LOCK" "$RETIRED"
    printf 'replacement' > "$LOCK"
fi
""")
        self.assert_result(
            self.run_bash(ACQUIRE_FAILURE, self.runtime), status=1,
            error="Application-state lock changed while it was opened.",
        )
        self.assertEqual(self.lock.read_text(), "replacement")
        self.assertEqual((self.work / "retired").read_text(), "original")
        self.assert_absent(self.marker)

    def test_flock_and_chmod_failures_close_fd_without_publishing_metadata(self):
        for command, diagnostic in (
            ("flock", "Application-state lock could not be acquired."),
            ("chmod", "Application-state lock permissions could not be set."),
        ):
            with self.subTest(command=command):
                fake = self.stub(command, 'printf "command failed\\n" >&2\nexit 69\n')
                self.assert_result(
                    self.run_bash(ACQUIRE_FAILURE, self.runtime), status=1, error=diagnostic,
                )
                original = self.assert_lock()
                fake.unlink()
                self.assert_result(self.run_bash(ACQUIRE, self.runtime))
                self.assertEqual(self.assert_lock(), original)

    def test_inherited_metadata_needs_fd_and_matching_runtime_boundary(self):
        self.lock.touch(mode=0o600)
        info = self.lock.stat()
        identity = f"{info.st_dev}:{info.st_ino}"
        for fd, expected in (("", identity), ("199", identity), ("200", ""), ("200", identity)):
            with self.subTest(fd=fd, identity=expected):
                self.env.update(HVO_APPLICATION_STATE_LOCK_FD=fd,
                                HVO_APPLICATION_STATE_LOCK_IDENTITY=expected)
                self.assert_result(
                    self.run_bash(ACQUIRE, self.runtime), status=1,
                    error="Inherited application-state lock metadata is invalid.",
                )
        other_lock = self.work / "other"
        other_lock.touch(mode=0o600)
        self.assert_result(
            self.run_bash(INHERIT, self.runtime, other_lock, "-x"), status=1,
            error="Inherited application-state lock does not match the runtime boundary.",
        )
        with self.subTest(lock_metadata="stale identity"):
            stale_identity = f"{info.st_dev}:{info.st_ino + 1}"
            self.assert_result(
                self.run_bash(INHERIT, self.runtime, self.lock, "-x", stale_identity), status=1,
                error="Inherited application-state lock does not match the runtime boundary.",
            )
        self.assert_lock()

    def test_inherited_descriptor_must_itself_hold_exclusive_lock(self):
        self.lock.touch(mode=0o600)
        for mode in ("", "-s"):
            with self.subTest(lock_mode=mode):
                self.assert_result(self.run_bash(INHERIT, self.runtime, self.lock, mode),
                                   status=1, error=UNHELD)
        with self.lock.open("rb") as other:
            fcntl.flock(other, fcntl.LOCK_EX | fcntl.LOCK_NB)
            with self.subTest(lock_held_by="another descriptor"):
                self.assert_result(self.run_bash(INHERIT, self.runtime, self.lock, ""),
                                   status=1, error=UNHELD)
        with self.subTest(lock_held_by="POSIX advisory write lock"):
            # exec keeps the POSIX lock associated with the process using descriptor 200.
            lock_and_exec = """
import fcntl
import os
import sys

fcntl.lockf(200, fcntl.LOCK_EX | fcntl.LOCK_NB)
os.execvp(sys.argv[1], sys.argv[1:])
"""
            check = (
                "grep -Eq '^lock:.*POSIX[[:space:]]+ADVISORY[[:space:]]+WRITE' "
                '"/proc/$BASHPID/fdinfo/200"\n' + ACQUIRE_INHERITED
            )
            self.assert_result(
                self.run_bash(
                    'exec 200<>"$1"\nshift\nexec "$@"\n',
                    self.lock, sys.executable, "-B", "-c", lock_and_exec,
                    *self.command(check, self.runtime),
                ),
                status=1, error=UNHELD,
            )
        self.assert_lock()

    def test_inherited_descriptor_cannot_use_hard_link(self):
        self.lock.touch(mode=0o600)
        alias = self.work / "alias"
        alias.hardlink_to(self.lock)
        self.assert_result(self.run_bash(INHERIT, self.runtime, self.lock, "-x"),
                           status=1, error=UNSAFE_LOCK)
        self.assertEqual(self.lock.stat().st_nlink, 2)
        self.assertTrue(alias.samefile(self.lock))

    def test_exec_child_inherits_lock_and_can_use_matching_marker(self):
        marker = f"schema\t1\ntransaction\t{TRANSACTION.upper()}"
        self.marker.write_text(marker)
        self.env["HVO_RESTORE_TRANSACTION_ID"] = TRANSACTION.upper()
        child = (
            'source "$1"\nIFS=:\nhvo_acquire_application_state_lock "$2"\n'
            'hvo_require_restore_marker_access reset\n'
            'printf "%s\\n" "$HVO_APPLICATION_LOCK_WAS_INHERITED"\n'
        )
        result = self.run_bash(
            ACQUIRE + 'exec "$BASH" --noprofile --norc -euo pipefail -c "$2" nested "$3" "$1"\n',
            self.runtime, child, HELPER,
        )
        self.assert_result(result, out="true\n")
        self.assertEqual(self.marker.read_text(), marker)
        self.assert_lock()

    def test_marker_guards_direct_operations_and_requires_exact_transaction(self):
        check = PREPARE + """
HVO_APPLICATION_LOCK_WAS_INHERITED="$3"
hvo_require_restore_marker_access "$2"
"""
        self.assert_result(self.run_bash(check, self.runtime, "start", "false"))
        self.assert_absent(self.marker)
        marker = f"schema\t1\ntransaction\t{TRANSACTION}\n"
        self.marker.write_text(marker)
        self.assert_result(self.run_bash(check, self.runtime, "restore", "false"))
        for operation, inherited, transaction in (
            ("start", "false", TRANSACTION),
            ("reset", "true", "f" * 32),
            ("start", "true", TRANSACTION[:-1]),
            ("reset", "true", "g" * 32),
        ):
            with self.subTest(operation=operation, inherited=inherited, transaction=transaction):
                self.env["HVO_RESTORE_TRANSACTION_ID"] = transaction
                self.assert_result(self.run_bash(check, self.runtime, operation, inherited),
                                   status=1, error=PENDING)
                self.assertEqual(self.marker.read_text(), marker)
        self.env["HVO_RESTORE_TRANSACTION_ID"] = TRANSACTION
        for malformed in (f"transaction\t{TRANSACTION}\n", marker.replace("\t", " "),
                          marker.replace(TRANSACTION, f"{TRANSACTION}\0")):
            self.marker.write_text(malformed)
            self.assert_result(self.run_bash(check, self.runtime, "start", "true"),
                               status=1, error=PENDING)
            self.assertEqual(self.marker.read_text(), malformed)
        self.assert_absent(self.lock)

    def test_marker_requires_prepared_boundary_and_defaults_to_direct_access(self):
        check = 'hvo_require_restore_marker_access start\n'
        self.assert_result(self.run_bash(check), status=1,
                           error="Application-state restore marker path is unavailable.")
        self.marker.write_text(f"schema\t1\ntransaction\t{TRANSACTION}\n")
        self.env["HVO_RESTORE_TRANSACTION_ID"] = TRANSACTION
        self.assert_result(self.run_bash(PREPARE + check, self.runtime), status=1, error=PENDING)

    def test_unsafe_marker_is_rejected_when_return_status_is_checked(self):
        target = self.work / "target"
        absent = self.work / "absent"
        marker = f"schema\t1\ntransaction\t{TRANSACTION}\n"
        target.write_text(marker)
        self.env["HVO_RESTORE_TRANSACTION_ID"] = TRANSACTION
        check = PREPARE + """
HVO_APPLICATION_LOCK_WAS_INHERITED=true
status=0
hvo_require_restore_marker_access "$2" || status=$?
exit "$status"
"""
        for kind in ("symlink", "dangling symlink", "hardlink", "directory"):
            if kind == "symlink":
                self.marker.symlink_to(target)
            elif kind == "dangling symlink":
                self.marker.symlink_to(absent)
            elif kind == "hardlink":
                self.marker.hardlink_to(target)
            else:
                self.marker.mkdir(mode=0o700)
            try:
                original = control_file_metadata(self.marker)
                for operation in ("restore", "start"):
                    with self.subTest(kind=kind, operation=operation):
                        self.assert_result(self.run_bash(check, self.runtime, operation),
                                           status=1, error=UNSAFE_MARKER)
                        self.assertEqual(control_file_metadata(self.marker), original)
                        self.assertEqual(target.read_text(), marker)
            finally:
                if kind == "directory":
                    shutil.rmtree(self.marker)
                else:
                    self.marker.unlink()
        self.assert_absent(absent)

    def test_marker_reader_failure_rejects_even_matching_output(self):
        parent = self.work / "-restore | pending"
        parent.mkdir(mode=0o700)
        marker_path = parent / MARKER_NAME
        marker = f"schema\t1\ntransaction\t{TRANSACTION}\n"
        marker_path.write_text(marker)
        call = self.work / "perl-call"
        self.env.update(HVO_RESTORE_TRANSACTION_ID=TRANSACTION, PERL_CALL=str(call))
        self.stub("perl", """
printf '%s\\n' "$#" "$1" > "$PERL_CALL"
cat >> "$PERL_CALL"
printf '%s' "$HVO_RESTORE_TRANSACTION_ID"
exit 7
""")
        check = PREPARE + """
HVO_APPLICATION_LOCK_WAS_INHERITED=true
status=0
hvo_require_restore_marker_access start || status=$?
exit "$status"
"""
        self.assert_result(self.run_bash(check, parent / "runtime"), status=1, error=PENDING)
        self.assertEqual(call.read_text(), f"2\n-ne\n{marker}")
        self.assertEqual(marker_path.read_text(), marker)

    @contextmanager
    def holding_lock(self):
        read_fd, write_fd = os.pipe()
        body = ACQUIRE + 'printf "ready\\n"\nIFS= read -r -u "$2" status\n(( status == 0 ))\n'
        with os.fdopen(read_fd) as read_pipe, os.fdopen(write_fd, "w") as write_pipe:
            with subprocess.Popen(
                self.command(body, self.runtime, read_pipe.fileno()), cwd=self.work, env=self.env,
                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                encoding="utf-8", pass_fds=(read_fd,), start_new_session=True, preexec_fn=reset_signals,
            ) as holder:
                try:
                    with selectors.DefaultSelector() as selector:
                        selector.register(holder.stdout, selectors.EVENT_READ)
                        self.assertTrue(selector.select(timeout=5), "Lock holder did not become ready.")
                        self.assertEqual(holder.stdout.readline(), "ready\n")
                    fdinfo = Path(f"/proc/{holder.pid}/fdinfo/200").read_text()
                    flags = next(line.split()[1] for line in fdinfo.splitlines()
                                 if line.startswith("flags:"))
                    self.assertEqual(int(flags, 8) & os.O_ACCMODE, os.O_RDWR)
                    yield holder, write_pipe
                finally:
                    if holder.poll() is None:
                        os.killpg(holder.pid, signal.SIGKILL)
                    holder.wait(timeout=5)
                    with self.assertRaises(ProcessLookupError):
                        os.killpg(holder.pid, 0)

    def test_contention_is_immediate_and_retry_reuses_file_after_exit(self):
        for status in (0, 1):
            with self.subTest(holder_exit=status):
                with self.holding_lock() as (holder, release):
                    original = self.assert_lock()
                    self.assert_result(
                        self.run_bash(ACQUIRE_FAILURE, self.work / "other-runtime"), status=1,
                        error="Another application-state operation is in progress.",
                    )
                    self.assertEqual(self.assert_lock(), original)
                    release.write(f"{status}\n")
                    release.flush()
                    self.assertEqual(holder.communicate(timeout=5), ("", ""))
                    self.assertEqual(holder.returncode, status)
                self.assert_result(self.run_bash(ACQUIRE, self.runtime))
                self.assertEqual(self.assert_lock(), original)
                self.assert_absent(self.marker)

    def test_hup_int_and_term_release_kernel_lock_without_unlinking_file(self):
        for signum in STOP_SIGNALS:
            with self.subTest(signal=signum):
                with self.holding_lock() as (holder, _):
                    original = self.assert_lock()
                    holder.send_signal(signum)
                    self.assertEqual(holder.communicate(timeout=5), ("", ""))
                    self.assertEqual(holder.returncode, -signum)
                self.assert_result(self.run_bash(ACQUIRE, self.runtime))
                self.assertEqual(self.assert_lock(), original)
                self.assert_absent(self.marker)


if __name__ == "__main__":
    unittest.main()
