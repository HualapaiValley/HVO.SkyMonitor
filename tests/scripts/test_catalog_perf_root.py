"""Offline contract tests for the catalog root mounted by the CameraAgent smoke scripts."""

import locale
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


LIBRARY = Path(__file__).resolve().parents[2] / "scripts/lib/catalog-perf-root.sh"
INVOCATIONS = (
    'assert_catalog_perf_root_shape "$@"',
    'assert_catalog_perf_root_shape "$@" || exit "$?"',
)


class CatalogPerfRootTests(unittest.TestCase):
    def setUp(self):
        tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(tmpdir.cleanup)
        self.work = Path(tmpdir.name).resolve()
        self.root = self.work / "catalog"

    def make_version(self, version="1.0", databases=("catalog.sqlite",)):
        directory = self.root / "versions" / version
        directory.mkdir(parents=True)
        for database in databases:
            (directory / database).touch()
        return directory

    def make_catalog(self, version="1.0", databases=("catalog.sqlite",)):
        directory = self.make_version(version, databases)
        (self.root / "current").symlink_to(f"versions/{version}")
        return directory

    def run_check(self, invocation, *arguments, cwd=None, env=None, setup=""):
        script = "\n".join((
            "set -euo pipefail",
            'source "$1"',
            "shift",
            setup,
            invocation,
            "printf 'continued\\n'",
        ))
        shell_env = {"PATH": os.environ.get("PATH", os.defpath), "LC_ALL": "C"}
        shell_env.update(env or {})
        return subprocess.run(
            ["bash", "-c", script, "catalog-perf-root-test", LIBRARY, *arguments],
            cwd=cwd or self.work,
            env=shell_env,
            capture_output=True,
            encoding="utf-8",
            timeout=5,
        )

    def assert_accepts(self, argument, **kwargs):
        for invocation in INVOCATIONS:
            with self.subTest(invocation=invocation):
                result = self.run_check(invocation, argument, **kwargs)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual("continued\n", result.stdout)
                self.assertEqual("", result.stderr)

    def assert_refuses(self, *arguments, diagnostic, **kwargs):
        for invocation in INVOCATIONS:
            with self.subTest(invocation=invocation):
                result = self.run_check(invocation, *arguments, **kwargs)
                self.assertEqual(2, result.returncode, result.stderr)
                self.assertEqual("", result.stdout)
                self.assertIn(diagnostic, result.stderr)

    def test_valid_single_version_paths(self):
        self.make_catalog()
        alias = self.work / "alias"
        alias.symlink_to(self.root, target_is_directory=True)
        for argument in (self.root, self.root.name, f"{self.root}/", alias, f"{alias}/../{self.root.name}"):
            with self.subTest(argument=argument):
                self.assert_accepts(argument)

    def test_symlinked_tmpdir_parent(self):
        self.make_catalog()
        alias = self.work / "linked-tmpdir"
        alias.symlink_to(self.work, target_is_directory=True)
        self.assert_accepts(alias / self.root.name, env={"TMPDIR": str(alias)})

    def test_cdpath_cannot_redirect_root_or_version(self):
        self.make_catalog()
        decoy = self.work / "decoy"
        (decoy / self.root.name).mkdir(parents=True)
        (decoy / "versions" / "1.0").mkdir(parents=True)
        for argument in (self.root, self.root.name):
            with self.subTest(argument=argument):
                self.assert_accepts(argument, env={"CDPATH": str(decoy)})

    def test_relative_root_named_dash(self):
        self.root = self.work / "-"
        self.make_catalog()
        self.assert_accepts(self.root.name)

    def test_root_path_with_symlink_before_parent_component_is_ambiguous(self):
        parent = self.work / "real-parent"
        child = parent / "child"
        child.mkdir(parents=True)
        alias = self.work / "alias"
        alias.symlink_to(child, target_is_directory=True)
        logical_root = self.root
        self.root = parent / self.root.name
        self.make_catalog()
        argument = f"{alias}/../{self.root.name}"
        diagnostic = 'is ambiguous because it combines a symbolic link with ".."'
        with self.subTest(logical_destination="missing"):
            self.assert_refuses(argument, diagnostic=diagnostic)
        logical_root.mkdir()
        with self.subTest(logical_destination="different"):
            self.assert_refuses(argument, diagnostic=diagnostic)

    def test_glob_characters_in_root_are_literal(self):
        self.root = self.work / "catalog [production]*?"
        self.make_catalog()
        self.assert_accepts(self.root)

    def test_root_name_ending_in_newline(self):
        self.root = self.work / "catalog\n"
        self.make_catalog()
        self.assert_accepts(self.root)

    def test_upgraded_root_counts_only_current_version(self):
        self.make_catalog()
        for version in ("2.0", "3.0", ".gc-2.0"):
            self.make_version(version)
        self.assert_accepts(self.root)

    def test_allowed_version_characters(self):
        pointer = self.root / "current"
        for version in ("9", "Z", "v1.0_RC+build-9"):
            with self.subTest(version=version):
                self.make_version(version)
                pointer.symlink_to(f"versions/{version}")
                self.assert_accepts(self.root)
                pointer.unlink()

    def test_empty_or_unset_root_from_a_valid_working_directory(self):
        self.make_catalog()
        for arguments in ((), ("",)):
            with self.subTest(arguments=arguments):
                self.assert_refuses(*arguments, diagnostic="was empty or unset.", cwd=self.root)

    def test_missing_path_or_regular_file(self):
        regular_file = self.work / "file"
        regular_file.touch()
        for path in (self.root, regular_file):
            with self.subTest(path=path):
                self.assert_refuses(path, diagnostic=f"must name a directory this process can enter: {path}\n")

    @unittest.skipIf(os.geteuid() == 0, "root can enter mode 0000 directories")
    def test_unenterable_root(self):
        self.make_catalog()
        self.root.chmod(0o000)
        self.addCleanup(self.root.chmod, 0o700)
        self.assert_refuses(self.root, diagnostic=f"must name a directory this process can enter: {self.root}\n")

    def test_current_must_be_a_symlink(self):
        self.make_version()
        pointer = self.root / "current"
        diagnostic = f'holding the "current" pointer, not a version directory: {self.root}\n'
        with self.subTest(current="missing"):
            self.assert_refuses(self.root, diagnostic=diagnostic)
        pointer.mkdir()
        with self.subTest(current="directory"):
            self.assert_refuses(self.root, diagnostic=diagnostic)
        pointer.rmdir()
        pointer.touch()
        with self.subTest(current="file"):
            self.assert_refuses(self.root, diagnostic=diagnostic)

    def test_version_directory_hint_names_the_root(self):
        version = self.make_catalog()
        self.assert_refuses(
            version,
            diagnostic=f"That path is a version directory. The root this variable takes is {self.root}.\n",
        )

    def test_invalid_current_targets_even_when_they_resolve(self):
        targets = (
            "versions/1.0/sub", "other/1.0", "versions/.", "versions/..",
            "versions/-1.0", "versions/.1.0", "versions/1.0 0", "versions/1.0@bad",
            "versions/1.0\\bad", "versions/1.0/", "Versions/1.0",
            str(self.work / "absolute-target"), "../escaped-target",
        )
        for index, target in enumerate(targets):
            with self.subTest(target=target):
                root = self.work / f"catalog-{index}"
                (root / "versions").mkdir(parents=True)
                directory = root / target
                directory.mkdir(parents=True, exist_ok=True)
                (directory / "catalog.sqlite").touch()
                (root / "current").symlink_to(target)
                self.assert_refuses(root, diagnostic=f"must target versions/PACKAGE_VERSION; it targets {target}.\n")

    def test_ascii_version_validation_under_utf8_collation(self):
        utf8_locale = "en_US.UTF-8"
        original = locale.setlocale(locale.LC_COLLATE)
        try:
            locale.setlocale(locale.LC_COLLATE, utf8_locale)
        except locale.Error:
            self.skipTest(f"{utf8_locale} is unavailable")
        finally:
            locale.setlocale(locale.LC_COLLATE, original)

        self.make_catalog("v1.é")
        self.assert_refuses(
            self.root, diagnostic="must target versions/PACKAGE_VERSION",
            env={"LC_ALL": utf8_locale},
            setup="shopt -u globasciiranges 2>/dev/null || true",
        )

    def test_current_target_ending_in_newline_is_not_trimmed(self):
        self.make_version()
        (self.root / "current").symlink_to("versions/1.0\n")
        self.assert_refuses(self.root, diagnostic="must target versions/PACKAGE_VERSION")

    def test_symlinked_versions_directory_is_refused_inside_root(self):
        self.make_catalog()
        versions = self.root / "versions"
        versions.rename(self.root / "stored-versions")
        versions.symlink_to("stored-versions", target_is_directory=True)
        self.assert_refuses(self.root, diagnostic=f"{versions} is one.")

    def test_symlinked_version_directory_is_refused_inside_root(self):
        version = self.make_catalog()
        version.rename(version.with_name("stored-version"))
        version.symlink_to("stored-version", target_is_directory=True)
        self.assert_refuses(self.root, diagnostic=f"{version} is one.")

    def test_broken_current(self):
        (self.root / "versions").mkdir(parents=True)
        (self.root / "current").symlink_to("versions/missing")
        self.assert_refuses(self.root, diagnostic='must resolve to a directory inside the same root')

    def test_readlink_failure_returns_two_in_both_call_forms(self):
        self.make_catalog()
        self.assert_refuses(
            self.root, diagnostic=f'Unable to read the "current" pointer at {self.root / "current"}.',
            setup="readlink() { return 1; }",
        )

    def test_zero_or_two_databases_are_refused(self):
        version = self.make_catalog(databases=())
        with self.subTest(database_count=0):
            self.assert_refuses(self.root, diagnostic="must contain exactly one catalog database")
        (version / "catalog.sqlite").touch()
        (version / "second.sqlite").touch()
        with self.subTest(database_count=2):
            self.assert_refuses(self.root, diagnostic="must contain exactly one catalog database")

    def test_symlinked_database_is_refused_with_or_without_a_real_database(self):
        version = self.make_catalog(databases=())
        (version / "catalog-data").touch()
        (version / "linked.sqlite").symlink_to("catalog-data")
        with self.subTest(regular_database=False):
            self.assert_refuses(self.root, diagnostic="must contain exactly one catalog database")
        (version / "real.sqlite").touch()
        with self.subTest(regular_database=True):
            self.assert_refuses(self.root, diagnostic="must contain exactly one catalog database")

    def test_non_databases_do_not_count(self):
        version = self.make_catalog()
        for filename in ("manifest.json", "LICENSE", "catalog.sqlite.sha256"):
            (version / filename).touch()
        self.assert_accepts(self.root)

    def test_embedded_newline_in_database_filename_counts_once(self):
        self.make_catalog(databases=("catalog\nsnapshot.sqlite",))
        self.assert_accepts(self.root)

    @unittest.skipIf(os.geteuid() == 0, "root can enumerate mode 0000 directories")
    def test_failed_database_walk_refuses_partial_results(self):
        version = self.make_catalog()
        unreadable = version / "unreadable"
        unreadable.mkdir()
        unreadable.chmod(0o000)
        self.addCleanup(unreadable.chmod, 0o700)
        self.assert_refuses(self.root, diagnostic=f"Unable to inspect catalog databases in {version}.")
