"""Offline contracts for the two catalog bundle entrypoints."""

import contextlib
from dataclasses import dataclass
import hashlib
import os
from pathlib import Path
import shutil
import signal
import sqlite3
import stat
import subprocess
import sys
import tempfile
import time
import unittest


REPO = Path(__file__).resolve().parents[2]
TOPOLOGY = Path("src/HVO.SkyMonitor.Astronomy/Data/d3-celestial-v0.7.32-topology.tsv")
SIGNALS = {signal.SIGHUP, signal.SIGINT, signal.SIGTERM}
TIMEOUT = 10


@dataclass(frozen=True)
class Bundle:
    recipe: str
    name: str
    database: str
    notice_suffix: str
    manifest_sha256: str

    @property
    def script(self):
        return Path(f"scripts/catalog/bundle-{self.recipe}.sh")

    @property
    def notices(self):
        return {
            f"{label}-{self.notice_suffix}.md": Path(f"docs/catalog/{self.recipe}-{label.lower()}.md")
            for label in ("LICENSE", "ATTRIBUTION")
        }


# Digests of the canonical manifests emitted by the original recipes with the
# checked-in notices. The scratch database stands in for the approved bytes.
STARS = Bundle(
    "hyg-v44", "HYG 4.4", "hyg_v44.sqlite", "HYG",
    "a2771706b07e515b70c949db037255298f3e3cbde20d0a98ca89c5ba264d55f7",
)
COMPOSED = Bundle(
    "hyg-v44-openngc", "HYG 4.4 + OpenNGC", "hyg_v44_openngc.sqlite", "HYG-OPENNGC",
    "fddd22a391095a4e235f090e569d3d609fbcae687073f7bca04719f2478014b4",
)
BUNDLES = (STARS, COMPOSED)


def reset_signals():
    # A noninteractive Bash cannot trap signals that were ignored on entry.
    for sig in SIGNALS:
        signal.signal(sig, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, SIGNALS)


class CatalogBundleScripts(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp(prefix="catalog-bundle-")).resolve()
        self.addCleanup(self.remove_scratch)
        self.checkout = self.root / "checkout ' [*]"
        self.work = self.root / "work area"
        self.work.mkdir()
        self.database = self.work / "input.sqlite"
        with contextlib.closing(sqlite3.connect(self.database)) as db:
            db.execute("CREATE TABLE fixture (name TEXT NOT NULL)")
            db.execute("INSERT INTO fixture VALUES ('offline bundle fixture')")
            db.commit()
        self.database_bytes = self.database.read_bytes()
        self.bin = self.root / "bin"
        self.bin.mkdir()
        self.marker = self.root / "ready"
        self.release = self.root / "release"
        self.env = {
            "PATH": str(self.bin),
            "HOME": str(self.root),
            "LC_ALL": "C",
            "BUNDLE_FAULT": "",
            "BUNDLE_MARKER": str(self.marker),
            "BUNDLE_RELEASE": str(self.release),
            "BUNDLE_PARENT": str(self.work),
        }
        if "BASH_COMPAT" in os.environ:
            self.env["BASH_COMPAT"] = os.environ["BASH_COMPAT"]
        for name in ("bash", "cat", "chmod", "cmp", "cp", "dirname", "ln", "mkdir", "mktemp", "mv",
                     "realpath", "rm", "sha256sum", "sleep", "sqlite3", "stat", "wc"):
            tool = shutil.which(name)
            self.assertIsNotNone(tool, f"the offline tests require {name} on PATH")
            real_tool = Path(tool).resolve(strict=True)
            (self.bin / name).symlink_to(real_tool)
            self.env[f"REAL_{name.upper()}"] = str(real_tool)
        (self.bin / "python3").symlink_to(Path(sys.executable).resolve(strict=True))

        for member in (
            TOPOLOGY,
            Path("scripts/catalog/catalog-common.sh"),
            *(bundle.script for bundle in BUNDLES),
            *(Path(f"scripts/catalog/{bundle.recipe}-common.sh") for bundle in BUNDLES),
            *(notice for bundle in BUNDLES for notice in bundle.notices.values()),
        ):
            destination = self.checkout / member
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(REPO / member, destination)
        self.install_database_fixture()
        self.install_tool("sqlite3", r'''
case "${1-}:$BUNDLE_FAULT" in
    --version:sqlite-version-failure)
        printf '3.45.1 partial version output\n'
        printf 'sqlite3: injected version failure\n' >&2
        exit 70
        ;;
    --version:sqlite-wrong-version)
        printf '3.44.0 fixture\n'
        exit 0
        ;;
    --version:*)
        printf '3.45.1 fixture\n'
        exit 0
        ;;
esac
if [[ "$BUNDLE_FAULT" == sqlite-database-failure && "$3" == -readonly ]]; then
    "$REAL_SQLITE3" "$@"
    printf 'sqlite3: injected database failure\n' >&2
    exit 71
fi
if [[ "$BUNDLE_FAULT" == sqlite-manifest-failure && "$4" == *'SELECT json_valid(document)'* ]]; then
    "$REAL_SQLITE3" "$@"
    printf 'sqlite3: injected manifest failure\n' >&2
    exit 72
fi
exec "$REAL_SQLITE3" "$@"
''')
        # sync -f flushes the entire filesystem. Keep this boundary local to the fixture.
        self.install_tool("sync", r'''
path="${!#}"
if [[ "$BUNDLE_FAULT" == staging-sync && "$path" == */.hyg*-bundle.* && -d "$path" ]]; then
    printf 'sync: injected staging failure\n' >&2
    exit 76
fi
if [[ "$BUNDLE_FAULT" == parent-sync && ( "$path" == . || "$path" == "$BUNDLE_PARENT" ) ]]; then
    printf 'sync: injected parent failure\n' >&2
    exit 77
fi
''')

    def remove_scratch(self):
        for directory, _, _ in os.walk(self.root):
            Path(directory).chmod(0o700)
        shutil.rmtree(self.root)
        self.assertFalse(self.root.exists())

    def install_database_fixture(self):
        # Replace only the database-specific pin and SQL checks in the scratch
        # libraries. Keep the real file verifier and both manifest validators.
        digest = hashlib.sha256(self.database_bytes).hexdigest()
        for bundle, validator in ((STARS, "hyg44"), (COMPOSED, "hygngc")):
            library = self.checkout / f"scripts/catalog/{bundle.recipe}-common.sh"
            with library.open("a", encoding="utf-8") as stream:
                stream.write(f'''
{validator}_validate_database() {{
    local result
    hyg_verify_file "$1" {len(self.database_bytes)} {digest} "catalog database"
    result="$(hyg_sqlite_scalar "$1" 'PRAGMA integrity_check;')"
    [[ "$result" == ok ]] || hyg_fail "fixture database integrity_check failed: $result"
}}
''')

    def install_tool(self, name, body, *, python=False):
        path = self.bin / name
        path.unlink(missing_ok=True)
        header = "#!/usr/bin/env python3\n" if python else "#!/usr/bin/env bash\nset -euo pipefail\n"
        path.write_text(header + body, encoding="utf-8")
        path.chmod(0o755)

    @contextlib.contextmanager
    def launch(self, *args, fault="", cwd=None, **environment):
        with subprocess.Popen(
            args, cwd=cwd or self.work, env={**self.env, "BUNDLE_FAULT": fault, **environment},
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            encoding="utf-8", preexec_fn=reset_signals, start_new_session=True,
        ) as child:
            try:
                yield child
            finally:
                try:
                    os.killpg(child.pid, 0)
                except ProcessLookupError:
                    pass
                else:
                    with contextlib.suppress(ProcessLookupError):
                        os.killpg(child.pid, signal.SIGKILL)
                    child.communicate(timeout=TIMEOUT)
                    self.fail(f"catalog invocation left a running process group: {child.pid}")

    def invoke(self, bundle, *args, **options):
        with self.launch(self.checkout / bundle.script, *args, **options) as child:
            return self.result(child)

    def result(self, child):
        stdout, stderr = child.communicate(timeout=TIMEOUT)
        return child.returncode, stdout, stderr

    def wait_for_marker(self, child):
        deadline = time.monotonic() + TIMEOUT
        while not self.marker.is_file():
            if child.poll() is not None:
                self.fail(f"catalog invocation exited before reaching the fault: {self.result(child)!r}")
            if time.monotonic() >= deadline:
                self.fail("catalog invocation did not reach the fault")
            time.sleep(0.01)

    def assert_bundle(self, bundle, output):
        self.assertEqual(
            {path.name for path in output.iterdir()},
            {"manifest.json", bundle.database, *bundle.notices},
        )
        self.assertEqual(output.lstat().st_mode, stat.S_IFDIR | 0o555)
        for path in output.iterdir():
            self.assertEqual(path.lstat().st_mode, stat.S_IFREG | 0o444, path.name)
        self.assertEqual((output / bundle.database).read_bytes(), self.database_bytes)
        for name, source in bundle.notices.items():
            self.assertEqual((output / name).read_bytes(), (REPO / source).read_bytes(), name)
        self.assertEqual(hashlib.sha256((output / "manifest.json").read_bytes()).hexdigest(), bundle.manifest_sha256)

    def assert_success(self, result, bundle, output):
        self.assertEqual(result, (
            0,
            f"Created verified {bundle.name} production bundle: {output}\n"
            f"Manifest SHA-256: {bundle.manifest_sha256}\n",
            "",
        ))
        self.assert_bundle(bundle, output)

    def test_cli_usage_and_help(self):
        invalid = (
            (), ("database",), ("db", "out", "extra"), ("", "out"), ("db", ""),
            ("--unknown", "out"), ("db", "--unknown"), ("--", "db"), ("--", "", "out"),
            ("--help", "out"),
        )
        (self.bin / "sqlite3").unlink()
        for bundle in BUNDLES:
            usage = f"Usage: {self.checkout / bundle.script} DATABASE OUTPUT_BUNDLE_DIRECTORY\n"
            for option in ("--help", "-h"):
                with self.subTest(recipe=bundle.recipe, option=option):
                    self.assertEqual(self.invoke(bundle, option), (0, "", usage))
            for args in invalid:
                with self.subTest(recipe=bundle.recipe, args=args):
                    self.assertEqual(self.invoke(bundle, *args), (2, "", usage))
        self.assertEqual(set(self.work.iterdir()), {self.database})

    def test_exact_bundle_with_relative_script_cdpath_and_ifs(self):
        relative_checkout = self.checkout.relative_to(self.root)
        decoy = self.root / "decoy"
        (decoy / relative_checkout / "scripts/catalog").mkdir(parents=True)
        bash_env = self.root / "shell settings"
        bash_env.write_text("IFS=':/|'\numask 077\n", encoding="utf-8")
        for bundle in BUNDLES:
            with self.subTest(recipe=bundle.recipe):
                output = self.work / bundle.recipe / "new output"
                with self.launch(
                    relative_checkout / bundle.script, self.database, output,
                    cwd=self.root, CDPATH=str(decoy), BASH_ENV=str(bash_env),
                ) as child:
                    self.assert_success(self.result(child), bundle, output)
                self.assertEqual(set(output.parent.iterdir()), {output})
        self.assertEqual(set(self.work.iterdir()), {self.database, *(self.work / b.recipe for b in BUNDLES)})

    def test_exact_bundles_from_documented_operands(self):
        for bundle in BUNDLES:
            with self.subTest(recipe=bundle.recipe):
                output = self.work / bundle.recipe
                self.assert_success(self.invoke(bundle, self.database, output), bundle, output)
        self.assertEqual(set(self.work.iterdir()), {self.database, *(self.work / b.recipe for b in BUNDLES)})

    def test_relative_operands_from_a_symlinked_working_directory(self):
        work_link = self.root / "work link"
        work_link.symlink_to(self.work, target_is_directory=True)
        for bundle in BUNDLES:
            with self.subTest(recipe=bundle.recipe):
                result = self.invoke(bundle, self.database.name, bundle.recipe, cwd=work_link, PWD=str(work_link))
                self.assert_success(result, bundle, self.work / bundle.recipe)
        self.assertEqual(set(self.work.iterdir()), {self.database, *(self.work / b.recipe for b in BUNDLES)})

    def test_leading_dashes_special_characters_and_safe_parent_traversal(self):
        database = self.work / "-input [é]'\\\t\n"
        database.write_bytes(self.database_bytes)
        (self.work / "existing").mkdir()
        for bundle in BUNDLES:
            with self.subTest(recipe=bundle.recipe):
                parent = self.work / f"-new {bundle.recipe} [*]'\\\t"
                output = parent / "-bundle\n"
                self.assert_success(
                    self.invoke(bundle, "--", database.name, f"{parent.name}/./absent/../{output.name}/"),
                    bundle, output,
                )
                self.assertEqual(set(parent.iterdir()), {output})

                output = parent / "relative-input"
                self.assert_success(self.invoke(bundle, f"existing/../{database.name}", output), bundle, output)
                self.assertEqual({path.name for path in parent.iterdir()}, {"-bundle\n", "relative-input"})

    def test_rejects_links_before_normalizing_paths(self):
        (self.work / "existing").mkdir()
        (self.work / "database-link").symlink_to(self.database)
        (self.work / "missing-link").symlink_to(self.work / "missing-target")
        outside = self.root / "outside"
        outside.mkdir()
        (outside / self.database.name).write_bytes(self.database_bytes)
        (self.work / "dir-link").symlink_to(outside, target_is_directory=True)
        expected_entries = set(self.work.iterdir())
        cases = (
            ("database-link", "output", "database", "database-link"),
            ("missing-link", "output", "database", "missing-link"),
            ("dir-link/input.sqlite", "output", "database", "dir-link"),
            ("dir-link/../input.sqlite", "output", "database", "dir-link"),
            ("absent/../database-link", "output", "database", "database-link"),
            ("input.sqlite", "database-link", "output bundle", "database-link"),
            ("input.sqlite", "missing-link/", "output bundle", "missing-link"),
            ("input.sqlite", "dir-link/nested/output", "output bundle", "dir-link"),
            ("input.sqlite", "dir-link/../output", "output bundle", "dir-link"),
            ("input.sqlite", "absent/../dir-link/nested/output", "output bundle", "dir-link"),
        )
        for bundle in BUNDLES:
            for database, output, operand, link in cases:
                with self.subTest(recipe=bundle.recipe, database=database, output=output):
                    self.assertEqual(self.invoke(bundle, database, output), (
                        1, "", f"catalog error: {operand} path contains a symbolic link: {self.work / link}\n",
                    ))
                    self.assertEqual(set(self.work.iterdir()), expected_entries)
                    self.assertEqual(set(outside.iterdir()), {outside / "input.sqlite"})
                    self.assertEqual(self.database.read_bytes(), self.database_bytes)

    def test_rejects_existing_output_and_non_directory_ancestors(self):
        empty = self.work / "empty"
        empty.mkdir()
        existing = self.work / "existing"
        existing.mkdir()
        (existing / "sentinel").write_bytes(b"retain this")
        for bundle in BUNDLES:
            for output in (self.database, empty, existing):
                with self.subTest(recipe=bundle.recipe, output=output):
                    inode = output.stat().st_ino
                    self.assertEqual(self.invoke(bundle, self.database, output), (
                        1, "", f"catalog error: output bundle already exists: {output}\n",
                    ))
                    self.assertEqual(output.stat().st_ino, inode)
            for output in ("input.sqlite/nested/output", "input.sqlite/../output"):
                with self.subTest(recipe=bundle.recipe, output=output):
                    self.assertEqual(self.invoke(bundle, self.database, output), (
                        1, "", f"catalog error: output bundle path component is not a directory: {self.database}\n",
                    ))
        self.assertEqual(set(self.work.iterdir()), {self.database, empty, existing})
        self.assertEqual(set(empty.iterdir()), set())
        self.assertEqual(set(existing.iterdir()), {existing / "sentinel"})
        self.assertEqual((existing / "sentinel").read_bytes(), b"retain this")
        self.assertEqual(self.database.read_bytes(), self.database_bytes)

    def test_rejects_invalid_database_paths_before_normalizing(self):
        for bundle in BUNDLES:
            for operand in ("input.sqlite/", "absent/../input.sqlite"):
                with self.subTest(recipe=bundle.recipe, operand=operand):
                    status, stdout, stderr = self.invoke(bundle, operand, "new/out")
                    self.assertEqual((status, stdout), (1, ""), stderr)
                    self.assertIn(operand, stderr)
                    self.assertEqual(set(self.work.iterdir()), {self.database})

    def test_wrong_sqlite_version_and_corrupt_topology(self):
        for bundle in BUNDLES:
            with self.subTest(recipe=bundle.recipe):
                result = self.invoke(bundle, "input.sqlite", "new/out", fault="sqlite-wrong-version")
                self.assertEqual(result, (1, "", "catalog error: sqlite3 3.45.1 is required; found 3.44.0\n"))
        topology = self.checkout / TOPOLOGY
        topology.write_bytes(b"x" + topology.read_bytes()[1:])
        for bundle in BUNDLES:
            with self.subTest(recipe=bundle.recipe):
                self.assertEqual(self.invoke(bundle, self.database, "new/out"), (
                    1, "", "catalog error: embedded constellation topology SHA-256 does not match its manifest\n",
                ))
        self.assertEqual(set(self.work.iterdir()), {self.database})

    def test_requires_staging_tools_before_building(self):
        (self.bin / "mktemp").unlink()
        for bundle in BUNDLES:
            with self.subTest(recipe=bundle.recipe):
                self.assertEqual(self.invoke(bundle, self.database, "out"), (
                    1, "", "catalog error: missing required command: mktemp\n",
                ))
        self.assertEqual(set(self.work.iterdir()), {self.database})

    def test_composed_requires_cmp_before_building(self):
        (self.bin / "cmp").unlink()
        self.assertEqual(self.invoke(COMPOSED, self.database, "new/out"), (
            1, "", "catalog error: missing required command: cmp\n",
        ))
        self.assertEqual(set(self.work.iterdir()), {self.database})

    def test_bad_database_and_notices_leave_no_bundle(self):
        bad_database = self.work / "invalid.sqlite"
        bad_database.write_bytes(b"bad")
        for bundle in BUNDLES:
            with self.subTest(recipe=bundle.recipe):
                self.assertEqual(self.invoke(bundle, bad_database, "new/out"), (
                    1, "", "catalog error: catalog database byte length does not match its manifest\n",
                ))
                self.assertEqual(set(self.work.iterdir()), {self.database, bad_database})

                license_source = self.checkout / bundle.notices[f"LICENSE-{bundle.notice_suffix}.md"]
                license_source.write_bytes(b"!" + license_source.read_bytes()[1:])
                diagnostic = (
                    "bundle manifest has an incompatible value for $.license.file.sha256"
                    if bundle == STARS else "composed catalog license source SHA-256 does not match its manifest"
                )
                self.assertEqual(self.invoke(bundle, self.database, "out"), (
                    1, "", f"catalog error: {diagnostic}\n",
                ))
                self.assertEqual(set(self.work.iterdir()), {self.database, bad_database})

    def test_composed_rejects_corrupt_attribution_before_staging(self):
        attribution = self.checkout / COMPOSED.notices["ATTRIBUTION-HYG-OPENNGC.md"]
        attribution.write_bytes(b"!" + attribution.read_bytes()[1:])
        self.assertEqual(self.invoke(COMPOSED, self.database, "new/out"), (
            1, "", "catalog error: composed catalog attribution source SHA-256 does not match its manifest\n",
        ))
        self.assertEqual(set(self.work.iterdir()), {self.database})

    def test_subprocess_failures_discard_partial_output(self):
        self.install_tool("stdin-path", r'''
import fcntl
import os
import sys

try:
    path = os.readlink(b"/proc/self/fd/0")
except FileNotFoundError:
    # macOS F_GETPATH writes a NUL-terminated path into a MAXPATHLEN buffer.
    path = fcntl.fcntl(0, fcntl.F_GETPATH, bytes(1024)).split(b"\0", 1)[0]
sys.stdout.buffer.write(path + b"\n")
''', python=True)
        self.install_tool("sha256sum", r'''
if [[ $# == 0 ]]; then
    path="$(stdin-path)"
else
    path="${!#}"
fi
case "$BUNDLE_FAULT:$path" in
    manifest-hash:*/manifest.json|topology-hash:*/d3-celestial-v0.7.32-topology.tsv)
        "$REAL_SHA256SUM" "$@"
        printf 'sha256sum: injected failure\n' >&2
        exit 73
        ;;
    malformed-hash:*/manifest.json) exit 0 ;;
esac
exec "$REAL_SHA256SUM" "$@"
''')
        self.install_tool("wc", r'''
"$REAL_WC" "$@"
if [[ "$BUNDLE_FAULT" == length || ( "$BUNDLE_FAULT" == manifest-length && "$(stdin-path)" == */manifest.json ) ]]; then
    printf 'wc: injected failure\n' >&2
    exit 74
fi
''')
        self.install_tool("cp", r'''
"$REAL_CP" "$@"
if [[ "$BUNDLE_FAULT" == copy ]]; then
    printf 'cp: injected failure after copying\n' >&2
    exit 75
fi
''')
        self.install_tool("cat", r'''
"$REAL_CAT" "$@"
if [[ "$BUNDLE_FAULT" == manifest-write ]]; then
    printf 'cat: injected failure after writing\n' >&2
    exit 78
fi
''')
        self.install_tool("mktemp", r'''
"$REAL_MKTEMP" "$@"
if [[ "$BUNDLE_FAULT" == mktemp ]]; then
    printf 'mktemp: injected failure after allocation\n' >&2
    exit 79
fi
''')
        self.install_tool("mv", r'''
if [[ "$BUNDLE_FAULT" == rename ]]; then
    printf 'mv: injected rename failure\n' >&2
    exit 80
fi
exec "$REAL_MV" "$@"
''')
        cases = (
            ("sqlite-version-failure", 70, "sqlite3: injected version failure\n"),
            ("sqlite-database-failure", 71, "sqlite3: injected database failure\n"),
            ("sqlite-manifest-failure", 1, "sqlite3: injected manifest failure\n"
             "catalog error: bundle manifest is malformed JSON\n"),
            ("manifest-hash", 73, "sha256sum: injected failure\n"),
            ("topology-hash", 73, "sha256sum: injected failure\n"),
            ("malformed-hash", 1, "catalog error: sha256sum did not report a SHA-256 digest\n"),
            ("length", 74, "wc: injected failure\n"),
            ("manifest-length", 74, "wc: injected failure\n"),
            ("copy", 75, "cp: injected failure after copying\n"),
            ("staging-sync", 76, "sync: injected staging failure\n"),
            ("manifest-write", 78, "cat: injected failure after writing\n"),
            ("mktemp", 79, "mktemp: injected failure after allocation\n"),
            ("rename", 80, "mv: injected rename failure\n"),
        )
        for bundle in BUNDLES:
            for fault, status, stderr in cases:
                with self.subTest(recipe=bundle.recipe, fault=fault):
                    parent = self.work / f"{bundle.recipe}-{fault}"
                    parent.mkdir()
                    output = parent / "out"
                    result = self.invoke(bundle, self.database, output, fault=fault)
                    if fault == "manifest-length" and bundle == STARS:
                        status = 1  # The star manifest validator maps document failures to exit 1.
                    self.assertEqual(result, (status, "", stderr))
                    self.assertEqual(set(parent.iterdir()), set())
                    if fault == "copy":
                        self.assert_success(self.invoke(bundle, self.database, output), bundle, output)
                        self.assertEqual(set(parent.iterdir()), {output})

    def test_parent_sync_failure_leaves_only_complete_bundle(self):
        for bundle in BUNDLES:
            with self.subTest(recipe=bundle.recipe):
                output = self.work / bundle.recipe
                self.assertEqual(self.invoke(bundle, self.database, output, fault="parent-sync"), (
                    77, "", "sync: injected parent failure\n",
                ))
                self.assert_bundle(bundle, output)
        self.assertEqual(set(self.work.iterdir()), {self.database, *(self.work / b.recipe for b in BUNDLES)})

    def test_concurrent_output_appearing_during_rename_is_preserved(self):
        self.install_tool("mv", r'''
destination="${!#}"
mkdir -- "$destination"
stat -c '%i' -- "$destination" > "$BUNDLE_MARKER"
if [[ "$BUNDLE_FAULT" != silent-skip ]]; then
    exec "$REAL_MV" "$@"
fi
''')
        outputs = set()
        for bundle in BUNDLES:
            for fault in ("concurrent-output", "silent-skip"):
                with self.subTest(recipe=bundle.recipe, fault=fault):
                    output = self.work / f"{bundle.recipe}-{fault}"
                    result = self.invoke(bundle, self.database, output, fault=fault)
                    self.assertEqual(result, (1, "", f"catalog error: output bundle already exists: {output}\n"))
                    self.assertEqual(output.stat().st_ino, int(self.marker.read_text(encoding="utf-8")))
                    self.assertEqual(set(output.iterdir()), set())
                    outputs.add(output)
                    self.assertEqual(set(self.work.iterdir()), {self.database, *outputs})

    def test_parent_replaced_during_staging(self):
        self.install_tool("sync", r'''
if [[ "${!#}" == */manifest.json ]]; then
    mv -T -- "$SWAP_PARENT" "$SWAP_PARENT.moved"
    if [[ "$BUNDLE_FAULT" == symlink ]]; then
        "$REAL_LN" -s -- "$BUNDLE_PARENT" "$SWAP_PARENT"
    else
        mkdir -- "$SWAP_PARENT"
    fi
fi
''')
        for bundle in BUNDLES:
            for replacement in ("symlink", "directory"):
                with self.subTest(recipe=bundle.recipe, replacement=replacement):
                    parent = self.work / f"{bundle.recipe}-{replacement}"
                    parent.mkdir()
                    result = self.invoke(
                        bundle, self.database, parent / "output",
                        fault=replacement, SWAP_PARENT=str(parent),
                    )
                    if replacement == "symlink":
                        diagnostic = "output bundle path contains a symbolic link"
                        self.assertEqual(parent.readlink(), self.work)
                    else:
                        diagnostic = "output parent is not a safe directory"
                        self.assertEqual(set(parent.iterdir()), set())
                    self.assertEqual(result, (1, "", f"catalog error: {diagnostic}: {parent}\n"))
                    self.assertEqual(set(parent.with_suffix(".moved").iterdir()), set())
                    self.assertFalse((self.work / "output").exists())

    def assert_cancelled(self, bundle, sig, *, release_child=False, shell_only=False):
        self.marker.unlink(missing_ok=True)
        self.release.unlink(missing_ok=True)
        parent = self.work / f"{bundle.recipe}-{sig.name}"
        parent.mkdir()
        with self.launch(self.checkout / bundle.script, self.database, parent / "out") as child:
            self.wait_for_marker(child)
            if shell_only:
                child.send_signal(sig)
            else:
                os.killpg(child.pid, sig)
            if release_child:
                self.release.touch()
            result = self.result(child)
        self.assertEqual(set(parent.iterdir()), set())
        self.assertEqual(result, (128 + sig, "", ""))

    def test_signals_clean_up_a_partially_copied_bundle(self):
        self.install_tool("cp", r'''
import os
from pathlib import Path
import shutil
import signal
import sys

for sig in (signal.SIGHUP, signal.SIGINT, signal.SIGTERM):
    signal.signal(sig, lambda number, frame: sys.exit(128 + number))
shutil.copyfile(sys.argv[-2], sys.argv[-1])
Path(os.environ["BUNDLE_MARKER"]).touch()
signal.pause()
''', python=True)
        for bundle in BUNDLES:
            for sig in sorted(SIGNALS):
                with self.subTest(recipe=bundle.recipe, signal=sig.name):
                    self.assert_cancelled(bundle, sig)

    def test_shell_signals_cancel_even_when_copy_succeeds(self):
        self.install_tool("cp", r'''
trap '' HUP INT TERM
"$REAL_CP" "$@"
: > "$BUNDLE_MARKER"
while [[ ! -e "$BUNDLE_RELEASE" ]]; do
    sleep 0.01
done
''')
        for bundle in BUNDLES:
            for sig in sorted(SIGNALS):
                with self.subTest(recipe=bundle.recipe, signal=sig.name):
                    self.assert_cancelled(bundle, sig, release_child=True, shell_only=True)

    def test_signals_during_temporary_directory_allocation(self):
        self.install_tool("mktemp", r'''
staging="$("$REAL_MKTEMP" "$@")"
: > "$BUNDLE_MARKER"
while [[ ! -e "$BUNDLE_RELEASE" ]]; do
    sleep 0.01
done
printf '%s\n' "$staging"
''')
        for bundle in BUNDLES:
            for sig in sorted(SIGNALS):
                with self.subTest(recipe=bundle.recipe, signal=sig.name):
                    self.assert_cancelled(bundle, sig, release_child=True)


if __name__ == "__main__":
    unittest.main()
