"""Exercise the CI sandbox preflight with private command shims."""

import json
from pathlib import Path
import secrets
import shutil
import subprocess
import sys
from textwrap import dedent
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "scripts/ci:script-sandbox"
PREREQUISITES = ("bwrap", "busybox", "prlimit", "gcc", "systemd-run")
PACKAGES = ("bubblewrap", "busybox-static", "gcc")
APT_UPDATE = ["apt-get", "update", "-qq"]
APT_INSTALL = ["apt-get", "install", "-y", "--no-install-recommends", *PACKAGES]
USER_PROBE = ["systemctl", "--user", "show-environment"]
USER_START = ["systemctl", "start", "user@1001.service"]
MOUNT_PROBE = ["findmnt", "-n", "-t", "cgroup2", "-o", "FS-OPTIONS", "--target", "/sys/fs/cgroup"]

SHIM_HEADER = """#!/usr/bin/env python3
import json
import os
from pathlib import Path
import sys

name = Path(sys.argv[0]).name
args = sys.argv[1:]
root = Path(os.environ["TMPDIR"])
with (root / "calls").open("a", encoding="utf-8") as log:
    print(json.dumps([name, *args]), file=log)
"""


class ScriptSandboxTests(unittest.TestCase):
    def setUp(self):
        # Keep TMPDIR private and at most 12 characters even in a deep checkout.
        while True:
            self.root = Path("/tmp") / f"s{secrets.token_hex(3)}"
            try:
                self.root.mkdir(mode=0o700)
                break
            except FileExistsError:
                continue
        self.addCleanup(shutil.rmtree, self.root)
        self.root.chmod(0o700)
        self.bin = self.root / "fake bin"
        self.bin.mkdir()
        self.log = self.root / "calls"
        self.installed = self.root / "packages"
        self.installed.write_text("\n".join(PACKAGES), encoding="utf-8")
        self.user_manager = self.root / "user-manager"
        self.user_manager.touch()

        # Only interpreters and the real mount-option parsing utilities are on PATH.
        for name in ("bash", "grep", "tr"):
            path = shutil.which(name)
            self.assertIsNotNone(path, f"{name} is required to run the suite")
            (self.bin / name).symlink_to(Path(path).resolve())
        (self.bin / "python3").symlink_to(Path(sys.executable).resolve())
        for name in PREREQUISITES:
            self.shim(name)

        self.shim("uname", """
            assert args == ["-s"], args
            print(os.environ.get("TEST_KERNEL", "Linux"))
        """)
        self.shim("id", """
            assert args == ["-u"], args
            if os.environ.get("TEST_ID_FAILURE"):
                print("id: simulated lookup failure", file=sys.stderr)
                sys.exit(5)
            print(os.environ.get("TEST_UID", "1001"))
        """)
        self.shim("systemctl", """
            manager = root / "user-manager"
            if args == ["--user", "show-environment"]:
                assert os.environ["XDG_RUNTIME_DIR"] == "/run/user/1001"
                if not manager.exists():
                    sys.exit("systemctl: user manager unavailable")
                print("FIXTURE_SYSTEMD_ENV=1")
            else:
                assert args == ["start", "user@1001.service"], args
                if os.environ.get("TEST_START_FAILURE"):
                    print("systemctl: simulated start failure", file=sys.stderr)
                    sys.exit(7)
                if not os.environ.get("TEST_MANAGER_STAYS_DOWN"):
                    manager.touch()
        """)
        self.shim("findmnt", """
            assert args == ["-n", "-t", "cgroup2", "-o", "FS-OPTIONS", "--target", "/sys/fs/cgroup"], args
            print(os.environ.get("TEST_MOUNT_OPTIONS", "rw,nsdelegate,memory_recursiveprot"))
            if os.environ.get("TEST_FINDMNT_FAILURE"):
                print("findmnt: simulated mount lookup failure", file=sys.stderr)
                sys.exit(1)
        """)
        self.shim("sudo", """
            assert args[0] in {"apt-get", "systemctl"}, args
            command = Path(os.environ["PATH"]) / args[0]
            if not command.is_file():
                print(f"sudo: {args[0]}: command not found", file=sys.stderr)
                sys.exit(127)
            os.execv(command, args)
        """)
        self.shim("dpkg-query", """
            assert len(args) == 3 and args[:2] == ["-W", "-f=${db:Status-Status}"], args
            if args[2] not in (root / "packages").read_text(encoding="utf-8").splitlines():
                sys.exit(1)
            print("installed", end="")
        """)
        self.shim("apt-get", f"""
            assert args in ({APT_UPDATE[1:]!r}, {APT_INSTALL[1:]!r}), args
            action = args[0]
            if os.environ.get("TEST_APT_FAILURE") == action:
                print(f"apt-get {{action}}: simulated download failure", file=sys.stderr)
                sys.exit(100)
            if action == "install":
                (root / "packages").write_text("\\n".join(args[3:]), encoding="utf-8")
                for name in ("bwrap", "busybox", "gcc"):
                    executable = Path(os.environ["PATH"]) / name
                    executable.write_text("#!/usr/bin/env bash\\nexit 0\\n", encoding="utf-8")
                    executable.chmod(0o700)
        """)

    def shim(self, name, body=""):
        path = self.bin / name
        path.write_text(SHIM_HEADER + dedent(body).lstrip("\n"), encoding="utf-8")
        path.chmod(0o700)

    def run_sandbox(self, *arguments, **overrides):
        self.log.write_text("", encoding="utf-8")
        result = subprocess.run(
            [str(SCRIPT), *arguments],
            cwd=self.root,
            env={
                "PATH": str(self.bin),
                "HOME": str(self.root),
                "TMPDIR": str(self.root),
                "XDG_RUNTIME_DIR": str(self.root),
                "LC_ALL": "C",
                **overrides,
            },
            capture_output=True,
            text=True,
            timeout=10,
            check=False,
        )
        self.calls = [json.loads(line) for line in self.log.read_text(encoding="utf-8").splitlines()]
        return result

    def make_unprovisioned(self):
        self.installed.write_text("", encoding="utf-8")
        self.user_manager.unlink()
        for name in ("bwrap", "busybox", "gcc"):
            (self.bin / name).unlink()

    def privileged_calls(self):
        return [call[1:] for call in self.calls if call[0] == "sudo"]

    def assert_qualified(self, result):
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Script sandbox qualification prerequisites present", result.stdout)
        self.assertIn("complete kernel-policy probe", result.stdout)
        self.assertEqual(result.stderr, "")

    def assert_failed(self, result, status, diagnostic=None):
        self.assertEqual(result.returncode, status, (result.stdout, result.stderr))
        self.assertEqual(result.stdout, "")
        if diagnostic is not None:
            self.assertIn(diagnostic, result.stderr)

    def test_requires_exactly_one_supported_flag(self):
        for arguments in ((), ("",), ("--unknown",), ("--verify", "extra"), ("--provision", "--verify")):
            with self.subTest(arguments=arguments):
                result = self.run_sandbox(*arguments)
                self.assert_failed(result, 2, "Usage:")
                self.assertIn("--verify", result.stderr)
                self.assertIn("--provision", result.stderr)
                self.assertEqual(self.calls, [])

    def test_verify_checks_user_manager_and_cgroup_mount_without_provisioning(self):
        self.assert_qualified(self.run_sandbox("--verify"))
        self.assertEqual(self.calls, [["uname", "-s"], ["id", "-u"], USER_PROBE, MOUNT_PROBE])

    def test_verify_requires_every_executable(self):
        for name in PREREQUISITES:
            with self.subTest(name=name):
                path = self.bin / name
                hidden = path.rename(self.root / name)
                try:
                    self.assert_failed(self.run_sandbox("--verify"), 1, f"{name}\n")
                    self.assertNotIn(USER_PROBE, self.calls)
                    self.assertEqual(self.privileged_calls(), [])
                finally:
                    hidden.rename(path)

    def test_verify_rejects_a_nonexecutable_file(self):
        (self.bin / "bwrap").chmod(0o600)
        self.assert_failed(self.run_sandbox("--verify"), 1, "bwrap\n")
        self.assertNotIn(USER_PROBE, self.calls)

    def test_verify_rejects_a_dangling_symlink(self):
        busybox = self.bin / "busybox"
        busybox.unlink()
        busybox.symlink_to(self.bin / "missing")
        self.assert_failed(self.run_sandbox("--verify"), 1, "busybox\n")

    def test_verify_accepts_a_symlink_to_an_executable(self):
        busybox = self.bin / "busybox"
        target = busybox.rename(self.root / "busybox-static")
        busybox.symlink_to(target)
        self.assert_qualified(self.run_sandbox("--verify"))

    def test_both_modes_reject_unsupported_platform_and_root_before_side_effects(self):
        for mode in ("--verify", "--provision"):
            for environment in ({"TEST_KERNEL": "Darwin"}, {"TEST_UID": "0"}):
                with self.subTest(mode=mode, environment=environment):
                    self.assert_failed(self.run_sandbox(mode, **environment), 1, "requires non-root Linux")
                    self.assertEqual(self.privileged_calls(), [])
                    self.assertNotIn(USER_PROBE, self.calls)

    def test_user_lookup_failure_stops_before_verification(self):
        self.assert_failed(self.run_sandbox("--verify", TEST_ID_FAILURE="1"), 5, "id: simulated lookup failure")
        self.assertEqual(self.calls, [["uname", "-s"], ["id", "-u"]])

    def test_verify_fails_when_the_user_manager_is_unavailable(self):
        self.user_manager.unlink()
        self.assert_failed(self.run_sandbox("--verify"), 1, "systemctl: user manager unavailable")
        self.assertIn(USER_PROBE, self.calls)
        self.assertNotIn(MOUNT_PROBE, self.calls)
        self.assertEqual(self.privileged_calls(), [])

    def test_verify_requires_an_exact_nsdelegate_mount_option(self):
        for options in ("", "rw,nosuid", "rw,nsdelegate-suffix", "rw,other-nsdelegate"):
            with self.subTest(options=options):
                self.assert_failed(self.run_sandbox("--verify", TEST_MOUNT_OPTIONS=options), 1)
                self.assertIn(MOUNT_PROBE, self.calls)

    def test_verify_fails_if_mount_lookup_fails_even_with_matching_output(self):
        self.assert_failed(self.run_sandbox("--verify", TEST_FINDMNT_FAILURE="1"), 1, "findmnt:")
        self.assertIn(MOUNT_PROBE, self.calls)

    def test_verify_fails_when_a_probe_command_is_missing(self):
        for name, status in (("uname", 127), ("id", 127), ("systemctl", 127),
                             ("findmnt", 1), ("tr", 1), ("grep", 127)):
            with self.subTest(name=name):
                path = self.bin / name
                hidden = path.rename(self.root / name)
                try:
                    self.assert_failed(self.run_sandbox("--verify"), status, f"{name}: command not found")
                finally:
                    hidden.rename(path)

    def test_provision_installs_starts_and_verifies_a_fresh_runner(self):
        self.make_unprovisioned()
        self.assert_qualified(self.run_sandbox("--provision"))
        self.assertEqual(self.privileged_calls(), [APT_UPDATE, APT_INSTALL, USER_START])
        self.assertEqual(self.calls[-2:], [USER_PROBE, MOUNT_PROBE])
        self.assert_qualified(self.run_sandbox("--verify"))
        self.assert_qualified(self.run_sandbox("--provision"))
        self.assertEqual(self.privileged_calls(), [])

    def test_provision_is_idempotent_when_already_installed(self):
        for name in ("sudo", "apt-get"):
            (self.bin / name).unlink()
        for attempt in (1, 2):
            with self.subTest(attempt=attempt):
                self.assert_qualified(self.run_sandbox("--provision"))
                self.assertEqual(self.privileged_calls(), [])
                self.assertEqual(self.calls[-2:], [USER_PROBE, MOUNT_PROBE])

    def test_provision_installs_the_static_package_even_if_busybox_is_on_path(self):
        self.installed.write_text("bubblewrap\ngcc", encoding="utf-8")
        self.assert_qualified(self.run_sandbox("--provision"))
        self.assertEqual(self.privileged_calls(), [APT_UPDATE, APT_INSTALL])
        self.assertIn("busybox-static", self.installed.read_text(encoding="utf-8").splitlines())

    def test_provision_starts_a_stopped_user_manager_with_packages_installed(self):
        self.user_manager.unlink()
        self.assert_qualified(self.run_sandbox("--provision"))
        self.assertEqual(self.privileged_calls(), [USER_START])
        self.assertEqual(self.calls[-2:], [USER_PROBE, MOUNT_PROBE])

    def test_provision_fails_without_a_package_manager(self):
        self.make_unprovisioned()
        (self.bin / "apt-get").unlink()
        self.assert_failed(self.run_sandbox("--provision"), 127, "apt-get: command not found")
        self.assertEqual(self.privileged_calls(), [APT_UPDATE])
        self.assertNotIn(USER_PROBE, self.calls)

    def test_provision_stops_on_package_download_errors(self):
        self.make_unprovisioned()
        for stage, expected_calls in (("update", [APT_UPDATE]), ("install", [APT_UPDATE, APT_INSTALL])):
            with self.subTest(stage=stage):
                result = self.run_sandbox("--provision", TEST_APT_FAILURE=stage)
                self.assert_failed(result, 100, f"apt-get {stage}: simulated download failure")
                self.assertEqual(self.privileged_calls(), expected_calls)
                self.assertNotIn(USER_PROBE, self.calls)

    def test_provision_stops_if_the_user_manager_fails_to_start(self):
        self.user_manager.unlink()
        result = self.run_sandbox("--provision", TEST_START_FAILURE="1")
        self.assert_failed(result, 7, "systemctl: simulated start failure")
        self.assertEqual(self.privileged_calls(), [USER_START])
        self.assertNotIn(MOUNT_PROBE, self.calls)

    def test_provision_rechecks_the_user_manager_after_a_successful_start(self):
        self.user_manager.unlink()
        result = self.run_sandbox("--provision", TEST_MANAGER_STAYS_DOWN="1")
        self.assert_failed(result, 1, "systemctl: user manager unavailable")
        self.assertEqual(self.privileged_calls(), [USER_START])
        self.assertEqual(self.calls[-1], USER_PROBE)
        self.assertNotIn(MOUNT_PROBE, self.calls)

    def test_provision_fails_when_a_prerequisite_is_still_missing_after_install(self):
        self.make_unprovisioned()
        (self.bin / "prlimit").unlink()
        self.assert_failed(self.run_sandbox("--provision"), 1, "prlimit\n")
        self.assertEqual(self.privileged_calls(), [APT_UPDATE, APT_INSTALL])
        self.assertNotIn(MOUNT_PROBE, self.calls)

    def test_provision_fails_if_mount_verification_fails_after_install_and_start(self):
        self.make_unprovisioned()
        self.assert_failed(self.run_sandbox("--provision", TEST_MOUNT_OPTIONS="rw"), 1)
        self.assertEqual(self.privileged_calls(), [APT_UPDATE, APT_INSTALL, USER_START])
        self.assertEqual(self.calls[-1], MOUNT_PROBE)


if __name__ == "__main__":
    unittest.main()
