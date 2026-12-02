"""Offline Linux contracts for directory publication and .NET runtime preflight."""

import errno
import importlib.util
import io
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


LIB = Path(__file__).resolve().parents[2] / "scripts" / "lib"
PUBLISHER = LIB / "atomic-directory-publish.py"
DOTNET_HOME = LIB / "dotnet-runtime-home.sh"
SPEC = importlib.util.spec_from_file_location("atomic_directory_publish", PUBLISHER)
publication = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(publication)

HOME_CHAIN = ".dotnet/corefx/Runtime/SharedMemory/.dotnet/shm"
RUNTIME_CHAIN = ".dotnet/shm"
DEFAULT_HOME = object()
TRACE_PROBE = r"""
mktemp() {
    local probe
    probe="$(command mktemp "$@")" || return 1
    printf '%s\n' "$probe" > "$PROBE_LOG"
    printf '%s\n' "$probe"
}
"""


class TemporaryDirectoryTest(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp()).resolve()
        self.addCleanup(shutil.rmtree, self.root)


class AtomicDirectoryPublishTests(TemporaryDirectoryTest):
    def setUp(self):
        super().setUp()
        self.staging = self.root / "staging"
        self.destination = self.root / "published"

    def run_cli(self, *args, cwd=None):
        return subprocess.run(
            [sys.executable, "-I", "-B", "-W", "error", PUBLISHER, *args],
            cwd=cwd or self.root, capture_output=True, text=True, timeout=5,
        )

    def assert_refused(self, *args, cwd=None):
        result = self.run_cli(*args, cwd=cwd)
        self.assertEqual(result.returncode, 1, result)
        self.assertEqual(result.stdout, "")
        self.assertTrue(result.stderr.startswith("Atomic directory publication failed: "), result)

    def create_directory(self, path, contents):
        path.mkdir()
        (path / "evidence").write_bytes(contents)
        return path.stat().st_ino

    def test_fresh_install_preserves_inode_and_contents(self):
        staged_inode = self.create_directory(self.staging, b"new evidence")
        result = self.run_cli("publish", self.staging, self.destination)
        self.assertEqual((result.returncode, result.stdout, result.stderr), (0, "installed\n", ""))
        self.assertFalse(os.path.lexists(self.staging))
        self.assertEqual(self.destination.stat().st_ino, staged_inode)
        self.assertEqual((self.destination / "evidence").read_bytes(), b"new evidence")

    def test_exchange_swaps_both_inodes_and_preserves_contents(self):
        staged_inode = self.create_directory(self.staging, b"new evidence")
        published_inode = self.create_directory(self.destination, b"previous evidence")
        result = self.run_cli("publish", self.staging, self.destination)
        self.assertEqual((result.returncode, result.stdout, result.stderr), (0, "exchanged\n", ""))
        self.assertEqual(self.destination.stat().st_ino, staged_inode)
        self.assertEqual(self.staging.stat().st_ino, published_inode)
        self.assertEqual((self.destination / "evidence").read_bytes(), b"new evidence")
        self.assertEqual((self.staging / "evidence").read_bytes(), b"previous evidence")

    def test_normalizes_real_paths_with_redundant_separators_and_dot_segments(self):
        self.staging.mkdir()
        (self.root / "sibling").mkdir()
        result = self.run_cli("publish", "./sibling/../staging//", f"/{self.destination}/./")
        self.assertEqual((result.returncode, result.stdout, result.stderr), (0, "installed\n", ""))
        self.assertTrue(self.destination.is_dir())
        self.assertFalse(os.path.lexists(self.staging))

    def test_refuses_publication_to_the_same_directory_even_through_aliases(self):
        staged_inode = self.create_directory(self.staging, b"unchanged")
        (self.staging / "child").mkdir()
        for alias in (self.staging, f"{self.staging}/", f"{self.staging}/.", "staging/child/..",
                      f"/{self.staging}"):
            with self.subTest(alias=alias):
                self.assert_refused("publish", self.staging, alias)
                self.assertEqual(self.staging.stat().st_ino, staged_inode)
                self.assertEqual((self.staging / "evidence").read_bytes(), b"unchanged")

    def test_refuses_non_siblings(self):
        self.staging.mkdir()
        other_parent = self.root / "other"
        other_parent.mkdir()
        destination = other_parent / "published"
        self.assert_refused("publish", self.staging, destination)
        self.assertTrue(self.staging.is_dir())
        self.assertFalse(os.path.lexists(destination))

    def test_refuses_empty_operands(self):
        for operand in ("staging", "destination", "parent"):
            with self.subTest(operand=operand):
                parent = self.root / operand
                work = parent / "work"
                work.mkdir(parents=True)
                staged = parent / "staging"
                staged.mkdir()
                published = parent / "published"
                args = {
                    "staging": ("publish", "", published),
                    "destination": ("publish", staged, ""),
                    "parent": ("probe", ""),
                }
                work_inode = work.stat().st_ino
                self.assert_refused(*args[operand], cwd=work)
                self.assertEqual(work.stat().st_ino, work_inode)
                self.assertTrue(staged.is_dir())
                self.assertFalse(os.path.lexists(published))
                self.assert_no_probe_directories()

    def test_refuses_missing_file_and_symlink_staging(self):
        target = self.root / "target"
        target_inode = self.create_directory(target, b"untouched")
        self.assert_refused("publish", self.staging, self.destination)
        self.staging.write_bytes(b"file")
        self.assert_refused("publish", self.staging, self.destination)
        self.assertEqual(self.staging.read_bytes(), b"file")
        self.staging.unlink()
        for link_target in (target, self.root / "missing"):
            self.staging.symlink_to(link_target, target_is_directory=True)
            try:
                for suffix in ("", "/", "/."):
                    with self.subTest(target=link_target, suffix=suffix):
                        self.assert_refused("publish", f"{self.staging}{suffix}", self.destination)
                        self.assertEqual(self.staging.readlink(), link_target)
                        self.assertFalse(os.path.lexists(self.destination))
            finally:
                self.staging.unlink()
        self.assertEqual(target.stat().st_ino, target_inode)
        self.assertEqual((target / "evidence").read_bytes(), b"untouched")

    def test_refuses_file_and_symlink_destination_without_changing_either_tree(self):
        staged_inode = self.create_directory(self.staging, b"staged")
        target = self.root / "target"
        target_inode = self.create_directory(target, b"untouched")
        self.destination.write_bytes(b"published file")
        self.assert_refused("publish", self.staging, self.destination)
        self.assertEqual(self.destination.read_bytes(), b"published file")
        self.destination.unlink()
        for link_target in (target, self.root / "missing"):
            self.destination.symlink_to(link_target, target_is_directory=True)
            try:
                for suffix in ("", "//", "/."):
                    with self.subTest(target=link_target, suffix=suffix):
                        self.assert_refused("publish", self.staging, f"{self.destination}{suffix}")
                        self.assertEqual(self.destination.readlink(), link_target)
            finally:
                self.destination.unlink()
        self.assertEqual(self.staging.stat().st_ino, staged_inode)
        self.assertEqual((self.staging / "evidence").read_bytes(), b"staged")
        self.assertEqual(target.stat().st_ino, target_inode)
        self.assertEqual((target / "evidence").read_bytes(), b"untouched")

    def test_refuses_symlinked_publication_parent_or_higher_ancestor(self):
        parent = self.root / "real" / "nested"
        parent.mkdir(parents=True)
        (parent / "staging").mkdir()
        direct_link = self.root / "parent-link"
        direct_link.symlink_to(parent, target_is_directory=True)
        upper_link = self.root / "ancestor-link"
        upper_link.symlink_to(parent.parent, target_is_directory=True)
        for alias in (direct_link, upper_link / "nested"):
            with self.subTest(parent=alias):
                self.assert_refused("publish", alias / "staging", alias / "published")
                self.assertTrue((parent / "staging").is_dir())
                self.assertFalse(os.path.lexists(parent / "published"))

    def test_refuses_invalid_ancestors_even_when_dotdot_would_erase_them(self):
        (self.root / "link").symlink_to(self.root, target_is_directory=True)
        (self.root / "file").touch()
        for ancestor in ("link", "file", "missing"):
            for operand in ("staging", "destination"):
                with self.subTest(ancestor=ancestor, operand=operand):
                    staging = self.root / f"{ancestor}-{operand}-staging"
                    destination = self.root / f"{ancestor}-{operand}-published"
                    staging.mkdir()
                    args = (f"{ancestor}/../{staging.name}", destination)
                    if operand == "destination":
                        args = (staging, f"{ancestor}/../{destination.name}")
                    self.assert_refused("publish", *args)
                    self.assertTrue(staging.is_dir())
                    self.assertFalse(os.path.lexists(destination))

    def assert_no_probe_directories(self):
        self.assertEqual(list(self.root.rglob(".atomic-directory-publish-probe-*")), [])

    def test_probe_succeeds_and_cleans_up(self):
        result = self.run_cli("probe", f"{self.root}/./")
        self.assertEqual((result.returncode, result.stdout, result.stderr), (0, "", ""))
        self.assert_no_probe_directories()

    def test_probe_refuses_invalid_parent_and_ancestors(self):
        nested = self.root / "real" / "nested"
        nested.mkdir(parents=True)
        (self.root / "link").symlink_to(nested.parent, target_is_directory=True)
        (self.root / "broken").symlink_to(self.root / "missing", target_is_directory=True)
        (self.root / "file").touch()
        for parent in ("missing", "file", "link", "broken", "link/nested", "link/../real/nested"):
            with self.subTest(parent=parent):
                self.assert_refused("probe", f"{parent}//")
                self.assert_no_probe_directories()

    def test_probe_cleans_up_when_renameat2_is_unavailable(self):
        with patch.object(publication.ctypes, "CDLL", return_value=object()) as load_libc:
            with self.assertRaisesRegex(RuntimeError, "does not expose renameat2"):
                publication.probe(str(self.root))
        load_libc.assert_called_once_with(None, use_errno=True)
        self.assert_no_probe_directories()

    def test_probe_cleans_up_when_setup_fails(self):
        real_mkdir = os.mkdir

        def mkdir(path, *args, **kwargs):
            if Path(path).name == "right":
                raise OSError(errno.ENOSPC, os.strerror(errno.ENOSPC))
            real_mkdir(path, *args, **kwargs)

        with patch.object(publication.os, "mkdir", side_effect=mkdir):
            with self.assertRaises(OSError) as error:
                publication.probe(str(self.root))
        self.assertEqual(error.exception.errno, errno.ENOSPC)
        self.assert_no_probe_directories()

    def test_probe_rejects_exchange_that_leaves_one_wrong_inode(self):
        def incomplete_exchange(_renameat2, source, destination, _flags):
            os.rename(source, source + "-original")
            os.rename(destination, source)
            os.mkdir(destination)

        with patch.object(publication, "rename", side_effect=incomplete_exchange):
            with self.assertRaisesRegex(RuntimeError, "did not swap both directory identities"):
                publication.probe(str(self.root))
        self.assert_no_probe_directories()

    def test_probe_rejects_install_that_publishes_the_wrong_inode(self):
        real_rename = publication.rename

        def incomplete_install(renameat2, source, destination, flags):
            if flags == publication.RENAME_NOREPLACE:
                os.rename(source, source + "-original")
                os.mkdir(destination)
            else:
                real_rename(renameat2, source, destination, flags)

        with patch.object(publication, "rename", side_effect=incomplete_install):
            with self.assertRaisesRegex(RuntimeError, "did not install the directory identity"):
                publication.probe(str(self.root))
        self.assert_no_probe_directories()

    def test_rename_preserves_kernel_errno(self):
        self.staging.mkdir()
        self.destination.mkdir()
        renameat2 = publication.load_renameat2()
        for source, expected in ((self.staging, errno.EEXIST), (self.root / "missing", errno.ENOENT)):
            with self.subTest(errno=expected):
                with self.assertRaises(OSError) as error:
                    publication.rename(renameat2, source, self.destination, publication.RENAME_NOREPLACE)
                self.assertEqual(error.exception.errno, expected)

    def test_publish_propagates_noreplace_errors_other_than_eexist(self):
        self.staging.mkdir()
        self.destination.mkdir()
        for number in (errno.ENOSYS, errno.EACCES, errno.EXDEV):
            fault = OSError(number, os.strerror(number))
            with self.subTest(errno=number), patch.object(publication, "rename", side_effect=fault) as rename:
                with self.assertRaises(OSError) as error:
                    publication.publish(str(self.staging), str(self.destination))
                self.assertIs(error.exception, fault)
                rename.assert_called_once()
                self.assertEqual(rename.call_args.args[-1], publication.RENAME_NOREPLACE)

    def test_fails_closed_on_non_linux_before_loading_libc(self):
        stderr = io.StringIO()
        with patch.object(sys, "platform", "darwin"), \
             patch.object(sys, "argv", [str(PUBLISHER), "probe", str(self.root)]), \
             patch.object(sys, "stderr", stderr), \
             patch.object(publication.ctypes, "CDLL") as load_libc:
            with self.assertRaises(SystemExit) as error:
                runpy.run_path(str(PUBLISHER), run_name="__main__")
        self.assertEqual(error.exception.code, 1)
        self.assertIn("requires Linux renameat2", stderr.getvalue())
        load_libc.assert_not_called()
        self.assert_no_probe_directories()

    def test_argparse_usage_errors_return_two(self):
        for args in ((), ("publish", self.staging), ("probe", self.root, "extra"), ("unknown",)):
            with self.subTest(args=args):
                result = self.run_cli(*args)
                self.assertEqual(result.returncode, 2, result)
                self.assertEqual(result.stdout, "")
                self.assertIn("usage:", result.stderr)


class DotnetRuntimeHomeTests(TemporaryDirectoryTest):
    def setUp(self):
        super().setUp()
        self.home = self.root / "home with spaces"
        self.runtime = self.root / "runtime"
        self.home.mkdir(mode=0o700)
        self.runtime.mkdir(mode=0o700)
        self.probe_log = self.root / "probe-path"

    def run_check(self, *, home=DEFAULT_HOME, runtime=None, stub="", guarded=False):
        env = {"PATH": os.defpath, "LC_ALL": "C", "PROBE_LOG": str(self.probe_log),
               "DOTNET_CLI_HOME": str(self.home)}
        if home is DEFAULT_HOME:
            home = self.home
        if home is not None:
            env["HOME"] = str(home)
        if runtime is not None:
            env["XDG_RUNTIME_DIR"] = str(runtime)
        call = "dotnet_runtime_home_check"
        if guarded:
            call += r""" || { status=$?; printf 'handled\n'; exit "$status"; }"""
        return subprocess.run(
            ["bash", "-euo", "pipefail", "-c", f'source "$1"\n{stub}\n{call}\n:', "test", DOTNET_HOME],
            env=env, cwd=self.root, capture_output=True, text=True, timeout=5,
        )

    def assert_usable(self, **kwargs):
        result = self.run_check(**kwargs)
        self.assertEqual((result.returncode, result.stdout, result.stderr), (0, "", ""), result)
        self.assertEqual(list(self.root.rglob(".hvo-dotnet-home.*")), [])

    def assert_refused(self, **kwargs):
        result = self.run_check(**kwargs)
        self.assertEqual(result.returncode, 1, result)
        self.assertEqual(result.stdout, "handled\n" if kwargs.get("guarded") else "")
        self.assertIn("DOTNET_CLI_HOME alone is insufficient", result.stderr)

    def assert_probe_at(self, directory, **kwargs):
        self.assert_usable(stub=TRACE_PROBE, **kwargs)
        probe = self.probe_log.read_text().removesuffix("\n")
        self.assertTrue(probe.startswith(f"{directory}/.hvo-dotnet-home."), probe)
        self.assertFalse(os.path.lexists(probe))

    def test_home_probes_the_deepest_existing_component(self):
        for runtime in (None, ""):
            with self.subTest(runtime=runtime):
                self.assert_probe_at(self.home, runtime=runtime)
        current = self.home
        for component in HOME_CHAIN.split("/"):
            current /= component
            current.mkdir()
            with self.subTest(component=current.relative_to(self.home)):
                self.assert_probe_at(current)

    def test_xdg_precedes_broken_home_and_probes_its_shm(self):
        (self.home / ".dotnet").touch()
        self.assert_probe_at(self.runtime, runtime=self.runtime)
        leaf = self.runtime / RUNTIME_CHAIN
        leaf.mkdir(parents=True)
        for home in (self.home, self.root / "missing", "", None):
            with self.subTest(home=home):
                self.assert_probe_at(leaf, runtime=self.runtime, home=home)

    def test_refuses_empty_unset_relative_and_missing_selected_roots(self):
        for home in (None, "", "home with spaces", self.root / "missing"):
            with self.subTest(home=home):
                self.assert_refused(home=home)
        for runtime in ("runtime", self.root / "missing"):
            with self.subTest(runtime=runtime):
                self.assert_refused(runtime=runtime)

    def test_normalizes_leading_repeated_and_trailing_slashes(self):
        with self.subTest(variable="HOME"):
            self.assert_probe_at(self.home, home=f"/{self.root}//{self.home.name}///")
        with self.subTest(variable="XDG_RUNTIME_DIR"):
            self.assert_probe_at(self.runtime, runtime=f"{self.runtime}/")

    def test_redundant_slashes_do_not_exhaust_probe_path_length(self):
        padding = os.pathconf(self.home, "PC_PATH_MAX") - 1 - len(os.fsencode(self.home))
        home = f"{self.home}{'/' * padding}"
        self.assertEqual(os.stat(home).st_ino, self.home.stat().st_ino)
        self.assert_probe_at(self.home, home=home)

    def test_refuses_symlinked_roots_and_ancestors_before_stat(self):
        link = self.root / "link"
        link.symlink_to(self.home, target_is_directory=True)
        (self.home / "nested").mkdir()
        stub = r"""stat() { printf 'stat called\n' >> "$PROBE_LOG"; command stat "$@"; }"""
        for path in (link, f"{link}///", link / "nested", f"{link}/../{self.home.name}"):
            for variable in ("home", "runtime"):
                with self.subTest(path=path, variable=variable):
                    self.probe_log.unlink(missing_ok=True)
                    self.assert_refused(stub=stub, **{variable: path})
                    self.assertFalse(self.probe_log.exists())

    def test_root_allows_read_and_search_but_refuses_group_or_world_write(self):
        for root, choice in ((self.home, {}), (self.runtime, {"runtime": self.runtime})):
            root.chmod(0o755)
            self.assert_usable(**choice)
            for mode in (0o770, 0o777):
                root.chmod(mode)
                with self.subTest(root=root, mode=oct(mode)):
                    self.assert_refused(**choice)

    def test_existing_nested_components_can_be_group_or_world_writable(self):
        for root, chain, choice in ((self.home, HOME_CHAIN, {}),
                                    (self.runtime, RUNTIME_CHAIN, {"runtime": self.runtime})):
            leaf = root / chain
            leaf.mkdir(parents=True)
            (root / ".dotnet").chmod(0o770)
            leaf.chmod(0o777)
            with self.subTest(root=root):
                self.assert_probe_at(leaf, **choice)

    def test_refuses_foreign_owners_and_failed_uid_lookup(self):
        foreign_owner = r"""stat() { printf '%s 700\n' "$((UID + 1))"; }"""
        self.assert_refused(runtime=self.runtime, stub=foreign_owner)
        self.assert_refused(stub=r'id() { printf "%s\n" "$((UID + 1))"; }')
        self.assert_refused(stub="id() { return 17; }", guarded=True)
        (self.home / ".dotnet").mkdir()
        foreign_nested_owner = r"""
stat() {
    if [[ "${@: -1}" == */.dotnet ]]; then
        printf '%s 700\n' "$((UID + 1))"
    else
        command stat "$@"
    fi
}
"""
        self.assert_refused(stub=foreign_nested_owner)

    def test_refuses_files_and_symlinks_at_existing_components(self):
        for root, chain, choice in ((self.home, HOME_CHAIN, {}),
                                    (self.runtime, RUNTIME_CHAIN, {"runtime": self.runtime})):
            for component in (root / ".dotnet", root / chain):
                component.parent.mkdir(parents=True, exist_ok=True)
                for kind in ("file", "symlink", "broken symlink"):
                    with self.subTest(component=component, kind=kind):
                        if kind == "file":
                            component.touch()
                        else:
                            target = self.root if kind == "symlink" else self.root / "missing"
                            component.symlink_to(target, target_is_directory=True)
                        try:
                            self.assert_refused(**choice)
                        finally:
                            component.unlink()

    @unittest.skipIf(os.geteuid() == 0, "directory mode checks require an unprivileged UID")
    def test_refuses_unwritable_or_unsearchable_directory(self):
        leaf = self.home / HOME_CHAIN
        leaf.mkdir(parents=True)
        for directory in (self.home, leaf):
            for mode in (0o500, 0o600):
                with self.subTest(directory=directory, mode=oct(mode)):
                    directory.chmod(mode)
                    try:
                        self.assert_refused()
                    finally:
                        directory.chmod(0o700)

    def test_mktemp_failure_fails_under_errexit_and_with_or_handler(self):
        for guarded in (False, True):
            with self.subTest(guarded=guarded):
                self.assert_usable(guarded=guarded)
                self.assert_refused(stub="mktemp() { return 17; }", guarded=guarded)
        self.assert_probe_at(self.home)

    def test_works_with_strict_shell_and_caller_ifs(self):
        for guarded in (False, True):
            with self.subTest(guarded=guarded):
                self.assert_usable(stub="IFS=$'\\n\\t'", guarded=guarded)
