"""Offline contracts for the HYG 4.4 and HYG 4.4 + OpenNGC build entry points."""

import ctypes
import hashlib
import os
from pathlib import Path
import re
import shutil
import signal
import stat
import subprocess
import tempfile
import time
import unittest


ROOT = Path(__file__).resolve().parents[2]
CATALOG = Path("scripts/catalog")
STAR = "build-hyg-v44.sh"
COMPOSED = "build-hyg-v44-openngc.sh"
STAR_BUNDLE = "hyg-v4.4-p4-s3-r1.bundle"
COMPOSED_BUNDLE = "hyg-v4.4-openngc-v20260501-p5-s4-r1.bundle"
SIGNALS = (signal.SIGHUP, signal.SIGINT, signal.SIGTERM)
CSV = b"id,ra,dec,mag\n1,2.5,-3.25,4.5\n"
GZIP = bytes.fromhex(
    "1f8b08000000000002ffcb4cd1294ad449494dd6c94d4ce732d431d233d5d135d6"
    "3332d531d133e502007d2640361e000000"
)

# Manifest digests from the unmodified builders at 3c95e0b0d2eb37d8304189a0f209ab0f83705064
# with the fixture libraries and tools below. Compare all other payloads directly.
MANIFEST_DIGESTS = {
    STAR: "3c28c8a9612ba74b93e1b352ec90abbd92b6fc075c6a6779d5672d1d9b05f822",
    COMPOSED: "e126fe4102616f29f90abb1cf76c4a9d8b8d650903dd70f4e3901b9283874f75",
}

# Keep the real shell orchestration, file checks, OpenNGC staging, and bundle writers.
# Swap the production-size SQL assertions for fixture assertions in the disposable copy.
STAR_VALIDATORS = """
hyg44_validate_database() {
    fixture_validate_database "$1" "$HYG44_DATABASE_LENGTH" "$HYG44_DATABASE_SHA256"
}
hyg44_validate_manifest() {
    hyg_validate_manifest_document "$1/$HYG_MANIFEST_FILE"
}
"""

COMPOSED_VALIDATORS = """
hygngc_validate_composition() {
    local integrity
    integrity="$(hyg_sqlite_scalar "$1" 'PRAGMA quick_check;')"
    [[ "$integrity" == ok ]] || hyg_fail "fixture composition integrity check failed"
}
hygngc_validate_database() {
    fixture_validate_database "$1" "$HYGNGC_DATABASE_LENGTH" "$HYGNGC_DATABASE_SHA256"
}
"""

FIXTURE_VALIDATOR = """
fixture_validate_database() {
    local integrity
    hyg_verify_file "$1" "$2" "$3" "catalog database"
    integrity="$(hyg_sqlite_scalar "$1" 'PRAGMA integrity_check;')"
    [[ "$integrity" == ok ]] || hyg_fail "fixture SQLite integrity check failed"
}
"""

TOOL = r"""#!/usr/bin/env bash
set -euo pipefail
tool="${0##*/}"
last="${@: -1}"
phase="$tool"
case "$tool" in
    cp)
        case "$last" in
            */hyg_v44.csv.gz) phase=copy-source ;;
            */stars-input.sqlite) phase=copy-stars ;;
            */openngc/database_files/*) phase=copy-openngc ;;
            */.hyg-bundle.*/hyg_v44.sqlite|*/.hyg-openngc-bundle.*/hyg_v44_openngc.sqlite) phase=bundle-copy ;;
            */hyg_v44_openngc.sqlite) phase=copy-for-composition ;;
        esac
        ;;
    sha256sum)
        case "$last" in
            */hyg_v44.csv.gz) phase=hash-compressed ;;
            */hyg_v44.csv) phase=hash-csv ;;
            */openngc-v20260501-outlines.sha256)
                if [[ "$1" == --check ]]; then
                    phase=verify-outlines
                else
                    phase=hash-outline-listing
                fi
                ;;
            */hyg_v44_openngc.sqlite) phase=hash-composed ;;
            */manifest.json) phase=hash-manifest ;;
        esac
        ;;
    wc)
        case "$("$REAL_TOOLS/realpath" -- "/proc/$$/fd/0")" in
            */hyg_v44.csv.gz) phase=size-compressed ;;
        esac
        ;;
    sqlite3)
        if [[ "$1" == --version ]]; then
            if [[ -f "$TOOL_LOG" && "$(<"$TOOL_LOG")" == *sqlite-identity* ]]; then
                phase=sqlite-version-gate
            else
                phase=sqlite-version
            fi
        elif [[ "$1" == -batch && "$2" == -noheader ]]; then
            case "$3" in
                :memory:)
                    if [[ "$4" == 'PRAGMA secure_delete;' ]]; then
                        phase=sqlite-identity
                    else
                        phase=sqlite-metadata
                    fi
                    ;;
                -readonly)
                    case "$4:$5" in
                        *':PRAGMA quick_check;') phase=check-composition ;;
                        */stars-input.sqlite:*) phase=check-stars ;;
                        */hyg_v44_openngc.sqlite:*) phase=check-composed ;;
                        *) phase=check-hyg ;;
                    esac
                    ;;
            esac
        else
            sql="$("$REAL_TOOLS/cat")"
            case "$sql" in
                *'CREATE TABLE source_hyg'*) phase=import-hyg ;;
                *'CREATE TABLE source_openngc'*) phase=compose ;;
                *'DROP TABLE build_transformations'*) phase=finish ;;
            esac
        fi
        ;;
    chmod)
        [[ "$1" != 0644 ]] || phase=make-writable
        ;;
    rm)
        case "$last" in
            */openngc) phase=remove-openngc ;;
            */.hyg-build.*|*/.hyg-openngc-build.*) phase=cleanup ;;
        esac
        ;;
    mv)
        if [[ "$last" == "${FIXTURE_OUTPUT:-}" ]]; then
            phase=publish
        fi
        ;;
    sync)
        case "$last" in
            "${FIXTURE_OUTPUT_PARENT:-}") phase=sync-parent ;;
            */.hyg-build.*|*/.hyg-openngc-build.*) phase=sync-stage ;;
        esac
        ;;
esac

printf '%s\n' "$phase" >> "$TOOL_LOG"
if [[ "$phase" == "${BLOCK_PHASE:-}" ]]; then
    "$REAL_TOOLS/sleep" 30 &
    printf '%s %s\n' "$$" "$!" > "$TOOL_READY"
    wait
fi

if [[ "$phase" == publish && "$phase" == "${FAIL_PHASE:-}" ]]; then
    printf 'injected failure in %s\n' "$phase" >&2
    exit "$FAIL_STATUS"
fi
if [[ "$phase" == publish && -n "${RACE:-}" ]]; then
    if [[ "$RACE" == symlink ]]; then
        "$REAL_TOOLS/ln" -s -- "$FIXTURE_OUTPUT_PARENT/race-target" "$last"
    else
        "$REAL_TOOLS/mkdir" -- "$last"
    fi
    if [[ "$RACE" == old-mv && "$1" == -nT ]]; then
        # GNU mv used to return success when -n skipped a destination.
        exit 0
    fi
fi

case "$phase" in
    curl)
        out=""
        url=""
        while (( $# > 0 )); do
            case "$1" in
                --fail|--location|--tlsv1.2|--) shift ;;
                --proto) [[ "$2" == '=https' ]]; shift 2 ;;
                --output) out="$2"; shift 2 ;;
                https://codeberg.org/astronexus/hyg.git/info/lfs/objects/*) url="$1"; shift ;;
                *) printf 'Unexpected curl argument: %s\n' "$1" >&2; exit 90 ;;
            esac
        done
        [[ -n "$out" && -n "$url" ]]
        "$REAL_TOOLS/cp" -- "$SOURCE_GZIP" "$out"
        ;;
    sqlite-version*) printf '%s fixture SQLite\n' "${SQLITE_VERSION:-3.45.1}" ;;
    sqlite-identity) printf '1\n' ;;
    sqlite-metadata)
        case "$4" in
            *'SELECT json_valid(document)'*) printf '1\n' ;;
            *'SELECT count(*) FROM (SELECT parent, key'*) printf '0\n' ;;
            *) printf 'Unexpected SQLite metadata query: %s\n' "$4" >&2; exit 91 ;;
        esac
        ;;
    check-*) printf 'ok\n' ;;
    import-hyg) "$REAL_TOOLS/cp" -- "$STAR_DB" "$1" ;;
    compose)
        "$REAL_TOOLS/cmp" -s -- "$STAR_DB" "$2"
        "$REAL_TOOLS/cp" -- "$COMPOSED_DB" "$2"
        ;;
    finish|sync*) ;;
    sqlite3) printf 'Unexpected SQLite call\n' >&2; exit 92 ;;
    *) "$REAL_TOOLS/$tool" "$@" ;;
esac

if [[ "$phase" == "${FAIL_PHASE:-}" ]]; then
    printf 'injected failure in %s\n' "$phase" >&2
    exit "$FAIL_STATUS"
fi
if [[ "$phase" == cleanup && -n "${CLEANUP_STATUS:-}" ]]; then
    printf 'injected failure in cleanup after removing staging\n' >&2
    exit "$CLEANUP_STATUS"
fi
"""


def digest(data):
    return hashlib.sha256(data).hexdigest()


def private_dir(path):
    path.mkdir(mode=0o700)
    path.chmod(0o700)
    return path


def write_file(path, data, mode=0o600):
    path.write_bytes(data)
    path.chmod(mode)
    return path


def remove_tree(root):
    # Bundlers intentionally publish read-only directories.
    for directory, _, _ in os.walk(root):
        Path(directory).chmod(0o700)
    shutil.rmtree(root)


def reset_child_signals():
    for signum in SIGNALS:
        signal.signal(signum, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, SIGNALS)


def session_members(session):
    members = []
    for record in Path("/proc").glob("[0-9]*/stat"):
        try:
            fields = record.read_text(encoding="utf-8", errors="replace").rpartition(") ")[2].split()
            if fields and int(fields[3]) == session:
                members.append(int(record.parent.name))
        except (FileNotFoundError, ProcessLookupError, PermissionError):
            continue
    return members


def drain_session(session, *, kill=False):
    deadline = time.monotonic() + 1
    while members := session_members(session):
        for pid in members:
            if kill:
                try:
                    os.kill(pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
            try:
                os.waitpid(pid, os.WNOHANG)
            except ChildProcessError:
                pass
        if time.monotonic() >= deadline:
            break
        time.sleep(0.01)
    return members


class CatalogBuildTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        # Adopt and reap canceled tool grandchildren even when the host's PID 1
        # does not reap orphans. Each invocation has its own Linux session.
        libc = ctypes.CDLL(None, use_errno=True)
        if libc.prctl(36, 1, 0, 0, 0) != 0:  # PR_SET_CHILD_SUBREAPER
            error = ctypes.get_errno()
            raise OSError(error, os.strerror(error))

    def setUp(self):
        temp_spelling = Path(tempfile.mkdtemp(prefix="hyg-build-contract-"))
        temp_spelling.chmod(0o700)
        self.work = temp_spelling.resolve()
        self.addCleanup(remove_tree, self.work)
        self.scratch = private_dir(self.work / "tmp")
        self.repo = private_dir(self.work / "repo")
        private_dir(self.repo / "scripts")
        self.catalog = private_dir(self.repo / CATALOG)
        self.outputs = private_dir(self.work / "outputs")
        self.log = self.work / "tool.log"
        self.ready = self.work / "tool.ready"
        self.inputs = private_dir(self.work / "input files")
        self.gz = write_file(self.inputs / "fixture.csv.gz", GZIP)
        fixture_root = ROOT / "tests/fixtures/catalog"
        self.star_db = fixture_root / "hyg-v44-subset.sqlite"
        self.composed_db = fixture_root / "hyg-v44-openngc-subset.sqlite"

        private_dir(self.repo / "docs")
        notices = private_dir(self.repo / "docs/catalog")
        for name in ("license", "attribution"):
            for suffix in ("", "-openngc"):
                filename = f"hyg-v44{suffix}-{name}.md"
                shutil.copyfile(ROOT / "docs/catalog" / filename, notices / filename)
                (notices / filename).chmod(0o600)
        private_dir(self.repo / "src")
        private_dir(self.repo / "src/HVO.SkyMonitor.Astronomy")
        topology = Path("src/HVO.SkyMonitor.Astronomy/Data/d3-celestial-v0.7.32-topology.tsv")
        private_dir(self.repo / topology.parent)
        write_file(self.repo / topology, (ROOT / topology).read_bytes())
        for script in (STAR, COMPOSED, "bundle-hyg-v44.sh", "bundle-hyg-v44-openngc.sh"):
            write_file(self.catalog / script, (ROOT / CATALOG / script).read_bytes(), 0o700)

        self.stars = private_dir(self.inputs / STAR_BUNDLE)
        write_file(self.stars / "hyg_v44.sqlite", self.star_db.read_bytes())
        write_file(self.stars / "manifest.json", b'{"fixture": true}\n')
        for kind in ("license", "attribution"):
            write_file(self.stars / f"{kind.upper()}-HYG.md", (notices / f"hyg-v44-{kind}.md").read_bytes())

        self.openngc = private_dir(self.inputs / "OpenNGC")
        database_files = private_dir(self.openngc / "database_files")
        ngc = write_file(database_files / "NGC.csv", b"Name;Type\nNGC0001;G\n")
        addendum = write_file(database_files / "addendum.csv", b"Name;Type\nIC0001;G\n")
        private_dir(self.openngc / "outlines")
        outlines = private_dir(self.openngc / "outlines/objects")
        outline = write_file(outlines / "NGC0001_lv1.txt", b"line 0.0 0.0 1.0 2.0 false * null\n")
        listing = f"{digest(outline.read_bytes())}  outlines/objects/{outline.name}\n".encode("utf-8")
        write_file(self.catalog / "openngc-v20260501-outlines.sha256", listing)

        def pins(prefix, data):
            return {f"{prefix}_LENGTH": len(data), f"{prefix}_SHA256": digest(data)}

        self.fixture_library("catalog-common.sh", {}, FIXTURE_VALIDATOR)
        self.fixture_library("hyg-v44-common.sh", {
            **pins("HYG44_COMPRESSED", GZIP),
            **pins("HYG44_DECOMPRESSED", CSV),
            **pins("HYG44_DATABASE", self.star_db.read_bytes()),
        }, STAR_VALIDATORS)
        self.fixture_library("hyg-v44-openngc-common.sh", {
            **pins("HYGNGC_DATABASE", self.composed_db.read_bytes()),
            **pins("OPENNGC_NGC", ngc.read_bytes()),
            **pins("OPENNGC_ADDENDUM", addendum.read_bytes()),
            **pins("OPENNGC_OUTLINE_LISTING", listing),
            "OPENNGC_OUTLINE_FILE_COUNT": 1,
        }, COMPOSED_VALIDATORS)

        tools = private_dir(self.work / "bin")
        real_tools = private_dir(self.work / "real-bin")
        fixture_tool = write_file(tools / "fixture-tool", TOOL.encode("utf-8"), 0o700)
        instrumented = (
            "chmod", "cmp", "cp", "find", "gzip", "mkdir", "mktemp", "mv", "realpath",
            "rm", "sha256sum", "sort", "sync", "wc",
        )
        for name in (*instrumented, "bash", "cat", "dirname", "ln", "sleep"):
            executable = shutil.which(name, path=os.defpath)
            self.assertIsNotNone(executable, f"missing offline tool: {name}")
            (real_tools / name).symlink_to(executable)
            (tools / name).symlink_to(fixture_tool if name in instrumented else executable)
        for name in ("curl", "sqlite3"):
            (tools / name).symlink_to(fixture_tool)

        self.env = {
            "PATH": str(tools),
            "LC_ALL": "C",
            "TMPDIR": str(temp_spelling / self.scratch.name),
            "REAL_TOOLS": str(real_tools),
            "TOOL_LOG": str(self.log),
            "TOOL_READY": str(self.ready),
            "SOURCE_GZIP": str(self.gz),
            "STAR_DB": str(self.star_db),
            "COMPOSED_DB": str(self.composed_db),
        }

    def fixture_library(self, filename, pins, extra):
        text = (ROOT / CATALOG / filename).read_text(encoding="utf-8")
        for name, value in pins.items():
            text, count = re.subn(rf'^readonly {name}=.*$', f'readonly {name}="{value}"', text, flags=re.M)
            self.assertEqual(count, 1, f"fixture pin missing or duplicated: {name}")
        write_file(self.catalog / filename, (text + extra).encode("utf-8"))

    def inputs_for(self, builder):
        if builder == STAR:
            return ["--source", self.gz]
        return ["--hyg-bundle", self.stars, "--openngc-source", self.openngc]

    def invoke(self, builder, arguments, output=None, *, on_ready=None, **env):
        self.log.unlink(missing_ok=True)
        self.ready.unlink(missing_ok=True)
        output_env = {}
        if output is not None:
            output_env = {"FIXTURE_OUTPUT": str(output), "FIXTURE_OUTPUT_PARENT": str(output.parent)}
        with subprocess.Popen(
            [self.repo.relative_to(self.work) / CATALOG / builder, *map(str, arguments)],
            cwd=self.work, env={**self.env, **output_env, **env},
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            encoding="utf-8", start_new_session=True, preexec_fn=reset_child_signals,
        ) as child:
            try:
                if on_ready is not None:
                    deadline = time.monotonic() + 4
                    while not self.ready.exists() or not self.ready.read_bytes().endswith(b"\n"):
                        self.assertIsNone(child.poll(), f"{builder} exited before the tool became ready")
                        self.assertLess(time.monotonic(), deadline, f"{builder} never reached the blocked tool")
                        time.sleep(0.01)
                    on_ready(child)
                stdout, stderr = child.communicate(timeout=4 if on_ready else 10)
            except subprocess.TimeoutExpired as error:
                self.fail(f"{builder} did not exit with its tools reaped after {error.timeout}s")
            finally:
                if child.poll() is None:
                    # Reap the leader through Popen itself. The census below owns the adopted descendants.
                    for pid in session_members(child.pid):
                        try:
                            os.kill(pid, signal.SIGKILL)
                        except ProcessLookupError:
                            pass
                    child.wait(timeout=4)
                survivors = drain_session(child.pid)
                if survivors:
                    drain_session(child.pid, kill=True)
                leftovers = [*self.scratch.iterdir(), *self.outputs.rglob(".hyg-*")]
                for path in leftovers:
                    if path.is_dir() and not path.is_symlink():
                        remove_tree(path)
                    else:
                        path.unlink(missing_ok=True)
                self.assertEqual(survivors, [], f"{builder} left processes in its session")
                self.assertEqual([p.relative_to(self.work) for p in leftovers], [], f"{builder} left temporary files")
        phases = self.log.read_text(encoding="utf-8").splitlines() if self.log.exists() else []
        return child.returncode, stdout, stderr, phases

    def assert_result(self, result, status):
        code, stdout, stderr, _ = result
        self.assertEqual(code, status, f"stdout:\n{stdout}\nstderr:\n{stderr}")

    def assert_success_protocol(self, result, builder, output):
        self.assert_result(result, 0)
        _, stdout, stderr, _ = result
        self.assertEqual(stderr, "")
        lines = stdout.splitlines()
        self.assertRegex(lines[0], r'^catalog sqlite3: path=.+ version="3\.45\.1 fixture SQLite" sha256=[0-9a-f]{64} secure_delete=1$')
        self.assertEqual(sum(line.startswith("catalog sqlite3:") for line in lines), 1)
        title, bundle = ("HYG 4.4", STAR_BUNDLE) if builder == STAR else ("HYG 4.4 + OpenNGC", COMPOSED_BUNDLE)
        self.assertEqual(lines[-2:], [
            f"Built deterministic {title} artifacts: {output}",
            f"Installable bundle: {output / bundle}",
        ])
        self.assertIn(f"Manifest SHA-256: {MANIFEST_DIGESTS[builder]}", lines)
        if builder == COMPOSED:
            data = self.composed_db.read_bytes()
            self.assertIn(f"Composed database: {len(data)} bytes, SHA-256 {digest(data)}", lines)

    def assert_payload(self, builder, output):
        if builder == STAR:
            bundle_name, db, suffix = STAR_BUNDLE, "hyg_v44.sqlite", ""
            database = self.star_db.read_bytes()
            files = {"hyg_v44.csv.gz": GZIP, "hyg_v44.csv": CSV, db: database}
        else:
            bundle_name, db, suffix = COMPOSED_BUNDLE, "hyg_v44_openngc.sqlite", "-openngc"
            database = self.composed_db.read_bytes()
            files = {}
        files[f"{bundle_name}/{db}"] = database
        for kind in ("license", "attribution"):
            name = f"{kind.upper()}-HYG{suffix.upper()}.md"
            files[f"{bundle_name}/{name}"] = (ROOT / f"docs/catalog/hyg-v44{suffix}-{kind}.md").read_bytes()
        manifest = f"{bundle_name}/manifest.json"
        self.assertEqual(
            {str(p.relative_to(output)) for p in output.rglob("*")},
            {*files, manifest, bundle_name},
        )
        for name, contents in files.items():
            self.assertEqual((output / name).read_bytes(), contents, name)
        data = (output / manifest).read_bytes()
        self.assertEqual(digest(data), MANIFEST_DIGESTS[builder], f"manifest:\n{data.decode('utf-8')}")
        self.assertEqual(stat.S_IMODE((output / bundle_name).stat().st_mode), 0o555)
        for name in (*files, manifest):
            self.assertEqual(stat.S_IMODE((output / name).stat().st_mode), 0o444, name)

    def test_offline_artifacts_match_merge_base(self):
        output = self.outputs / "hyg"
        result = self.invoke(STAR, [*self.inputs_for(STAR), output], output)
        self.assert_success_protocol(result, STAR, output)
        self.assertNotIn("curl", result[3])
        self.assert_payload(STAR, output)
        composed = self.outputs / "composed"
        result = self.invoke(COMPOSED, [
            "--hyg-bundle", output / STAR_BUNDLE, "--openngc-source", self.openngc, composed,
        ], composed)
        self.assert_success_protocol(result, COMPOSED, composed)
        self.assertNotIn("curl", result[3])
        self.assert_payload(COMPOSED, composed)

    def test_explicit_fetch_uses_the_same_fixture_and_protocol(self):
        output = self.outputs / "fetch"
        result = self.invoke(STAR, ["--fetch", output], output)
        self.assert_success_protocol(result, STAR, output)
        self.assertEqual(result[3].count("curl"), 1)
        self.assertIn("Fetching explicitly requested pinned HYG 4.4 source: https://", result[1])
        self.assert_payload(STAR, output)

    def test_help_and_usage_errors(self):
        output = self.outputs / "absent"
        for builder in (STAR, COMPOSED):
            inputs = self.inputs_for(builder)
            for flag in ("-h", "--help"):
                with self.subTest(builder=builder, help=flag):
                    result = self.invoke(builder, [flag])
                    self.assert_result(result, 0)
                    self.assertEqual(result[1], "")
                    self.assertIn("Usage:", result[2])
                    self.assertEqual(result[3], [])
            options = ["--source"] if builder == STAR else ["--hyg-bundle", "--openngc-source"]
            cases = [
                [], [output], inputs, [*inputs, output, output], [*inputs, "--", output, "extra"],
                [*inputs, "--", "-output"], [*inputs, "-output"], [*inputs, ""],
                [*inputs, "--unknown", output], ["--help", "--unknown"], [*inputs, "--help", output],
                [*inputs, "--", "--help"],
            ]
            for index, option in enumerate(options):
                other = inputs[2:] if index == 0 else inputs[:2]
                cases += [
                    [*inputs, option, "duplicate", output], [*other, output, option],
                    [*other, option, "", output], [*other, option, "--", output],
                    [*other, option, "-input", output],
                ]
            if builder == STAR:
                cases += [["--fetch", "--fetch", output], [*inputs, "--fetch", output],
                          ["--fetch", *inputs, output]]
            for args in cases:
                with self.subTest(builder=builder, args=args):
                    result = self.invoke(builder, args)
                    self.assert_result(result, 2)
                    self.assertEqual(result[1], "")
                    self.assertIn("Usage:", result[2])
                    self.assertEqual(result[3], [])
                    self.assertFalse(output.exists())

    def test_end_of_options_and_path_aliases_with_hostile_shell_environment(self):
        alias = self.work / "inputs alias"
        alias.symlink_to(self.inputs, target_is_directory=True)
        output_alias = self.work / "outputs alias"
        output_alias.symlink_to(self.outputs, target_is_directory=True)
        decoy = private_dir(self.work / "decoy")
        private_dir(decoy / "repo")
        private_dir(decoy / "repo/scripts")
        private_dir(decoy / "repo" / CATALOG)
        bash_env = write_file(self.work / "bash-env", b"IFS=/:; export IFS\n")

        local_source = write_file(self.work / "-source.gz", GZIP)
        for builder, args in (
            (STAR, ["--source", "./" + local_source.name]),
            (COMPOSED, ["--openngc-source", alias / self.openngc.name, "--hyg-bundle", alias / self.stars.name]),
        ):
            with self.subTest(builder=builder):
                output = self.outputs / f"new parent/-{builder} output"
                result = self.invoke(builder, [*args, "--", output_alias / output.relative_to(self.outputs)],
                                     output, CDPATH=str(decoy), BASH_ENV=str(bash_env))
                self.assert_success_protocol(result, builder, output)
                self.assert_payload(builder, output)
        self.assertEqual(local_source.read_bytes(), GZIP)
        output = self.outputs / "output first"
        result = self.invoke(STAR, [output, "--source", alias / self.gz.name, "--"], output)
        self.assert_success_protocol(result, STAR, output)

    def test_rejects_unsafe_or_existing_destinations(self):
        file = write_file(self.outputs / "file", b"keep")
        occupied = private_dir(self.outputs / "occupied")
        sentinel = write_file(occupied / "sentinel", b"keep")
        empty = private_dir(self.outputs / "empty")
        dangling = self.outputs / "dangling"
        dangling.symlink_to("absent")
        link = self.outputs / "link"
        link.symlink_to(empty, target_is_directory=True)
        for builder in (STAR, COMPOSED):
            for output, diagnostic in (
                (file, "already exists"), (occupied, "already exists"), (empty, "already exists"),
                (dangling, "symbolic link"), (link, "symbolic link"),
                (f"{link}/./", "symbolic link"),
                (self.outputs / "nested/../absent", "'..' component"),
                (f"{self.outputs}/absent\n", "newline"), ("/", "refusing root"),
            ):
                with self.subTest(builder=builder, output=output):
                    result = self.invoke(builder, [*self.inputs_for(builder), output])
                    self.assert_result(result, 1)
                    self.assertIn(diagnostic, result[2])
                    self.assertNotIn("mktemp", result[3])
        self.assertEqual(file.read_bytes(), b"keep")
        self.assertEqual(sentinel.read_bytes(), b"keep")
        self.assertEqual(list(empty.iterdir()), [])
        self.assertTrue(dangling.is_symlink())
        self.assertTrue(link.is_symlink())
        self.assertEqual({p.name for p in self.outputs.iterdir()}, {"file", "occupied", "empty", "dangling", "link"})

    def test_rejects_unsafe_and_incorrect_input_paths(self):
        output = self.outputs / "absent"
        for builder in (STAR, COMPOSED):
            inputs = self.inputs_for(builder)
            for index in range(1, len(inputs), 2):
                original = inputs[index]
                link = self.inputs / f"{original.name}.link"
                link.symlink_to(original, target_is_directory=original.is_dir())
                dangling = self.inputs / f"{original.name}.dangling"
                dangling.symlink_to("missing")
                newline = original.with_name(original.name + "\n")
                if original.is_dir():
                    private_dir(newline)
                else:
                    write_file(newline, original.read_bytes())
                for path, diagnostic in (
                    (link, "symbolic link"), (f"{link}/.", "symbolic link"), (dangling, "symbolic link"),
                    (original.parent / "ignored/.." / original.name, "'..' component"),
                    (newline, "newline"),
                    (original.with_name("missing"), "missing or is not"),
                ):
                    with self.subTest(builder=builder, option=inputs[index - 1], path=path):
                        args = [*inputs, output]
                        args[index] = path
                        result = self.invoke(builder, args, output)
                        self.assert_result(result, 1)
                        self.assertIn(diagnostic, result[2])
                        self.assertFalse(output.exists())
        # A non-regular file must be rejected before a copy can block reading it.
        fifo = self.inputs / "fifo"
        os.mkfifo(fifo, mode=0o600)
        result = self.invoke(STAR, ["--source", fifo, output], output)
        self.assert_result(result, 1)
        self.assertIn("not a regular file", result[2])
        self.assertNotIn("copy-source", result[3])

    def test_pinned_input_checks_and_wrong_sqlite_version_fail_before_build(self):
        output = self.outputs / "absent"
        bad_gzip = write_file(self.inputs / "bad.gz", b"bad")
        result = self.invoke(STAR, ["--source", bad_gzip, output], output)
        self.assert_result(result, 1)
        self.assertIn("compressed HYG source byte length", result[2])
        self.assertNotIn("gzip", result[3])
        (self.openngc / "outlines/objects/NGC0001_lv1.txt").unlink()
        (self.openngc / "outlines/objects/NGC0001_lv1.txt").symlink_to("missing")
        result = self.invoke(COMPOSED, [*self.inputs_for(COMPOSED), output], output)
        self.assert_result(result, 1)
        self.assertIn("exactly the listed regular files", result[2])
        self.assertNotIn("compose", result[3])
        for builder in (STAR, COMPOSED):
            with self.subTest(builder=builder):
                result = self.invoke(builder, [*self.inputs_for(builder), output], output, SQLITE_VERSION="9.99.9")
                self.assert_result(result, 1)
                self.assertTrue(result[1].startswith("catalog sqlite3:"))
                self.assertIn("sqlite3 3.45.1 is required; found 9.99.9", result[2])
                self.assertNotIn("mktemp", result[3])
                self.assertFalse(output.exists())

    def test_propagates_tool_failures_at_each_build_phase(self):
        common = ("sqlite-version-gate", "mkdir", "mktemp", "bundle-copy", "hash-manifest",
                  "sync-stage", "publish", "sync-parent")
        for builder, phases in (
            (STAR, ("copy-source", "size-compressed", "hash-compressed", "gzip", "hash-csv", "import-hyg", "check-hyg")),
            (COMPOSED, ("sqlite-metadata", "copy-stars", "check-stars", "find", "sort", "copy-openngc",
                        "hash-outline-listing", "verify-outlines", "copy-for-composition", "make-writable",
                        "compose", "check-composition",
                        "finish", "hash-composed", "check-composed", "cmp", "remove-openngc")),
        ):
            for index, phase in enumerate((*phases, *common)):
                with self.subTest(builder=builder, phase=phase):
                    output = self.outputs / f"{builder}.{phase}"
                    status = 40 + index
                    result = self.invoke(builder, [*self.inputs_for(builder), output], output,
                                         FAIL_PHASE=phase, FAIL_STATUS=str(status))
                    self.assertIn(phase, result[3], "tool fault was never reached")
                    self.assert_result(result, status)
                    self.assertNotIn("Built deterministic", result[1])
                    if phase == "sync-parent":
                        self.assert_payload(builder, output)
                    else:
                        self.assertFalse(output.exists(), "published an output after a failed build phase")
        output = self.outputs / "failed fetch"
        result = self.invoke(STAR, ["--fetch", output], output, FAIL_PHASE="curl", FAIL_STATUS="77")
        self.assert_result(result, 77)
        self.assertIn("injected failure in curl", result[2])
        self.assertFalse(output.exists())

    def test_publish_race_does_not_replace_a_destination(self):
        for builder in (STAR, COMPOSED):
            for race in ("directory", "old-mv", "symlink"):
                with self.subTest(builder=builder, race=race):
                    output = self.outputs / f"{builder}.{race}"
                    result = self.invoke(builder, [*self.inputs_for(builder), output], output, RACE=race)
                    self.assertIn("publish", result[3])
                    self.assert_result(result, 1)
                    self.assertNotIn("Built deterministic", result[1])
                    if race == "symlink":
                        self.assertTrue(output.is_symlink())
                        self.assertEqual(output.readlink(), self.outputs / "race-target")
                    else:
                        self.assertEqual(list(output.iterdir()), [])
        self.assertFalse((self.outputs / "race-target").exists())

    def test_signal_cancellation_reaps_tools_and_recovers(self):
        for builder in (STAR, COMPOSED):
            for signum in SIGNALS:
                for existing in (False, True):
                    with self.subTest(builder=builder, signal=signum.name, existing=existing):
                        output = self.outputs / f"{builder}.{signum.name}.{existing}"

                        def cancel(child):
                            if existing:
                                private_dir(output)
                                write_file(output / "sentinel", b"keep")
                            tool_pids = set(map(int, self.ready.read_text(encoding="utf-8").split()))
                            self.assertTrue(tool_pids.issubset(session_members(child.pid)))
                            child.send_signal(signum)

                        result = self.invoke(builder, [*self.inputs_for(builder), output], output, on_ready=cancel,
                                             BLOCK_PHASE="bundle-copy")
                        self.assert_result(result, 128 + signum)
                        self.assertNotIn("Built deterministic", result[1])
                        if existing:
                            self.assertEqual(list(output.iterdir()), [output / "sentinel"])
                            self.assertEqual((output / "sentinel").read_bytes(), b"keep")
                            continue
                        self.assertFalse(output.exists())
                        retried = self.invoke(builder, [*self.inputs_for(builder), output], output)
                        self.assert_success_protocol(retried, builder, output)
                        self.assert_payload(builder, output)

    def test_signal_after_rename_preserves_the_complete_publication(self):
        for builder in (STAR, COMPOSED):
            with self.subTest(builder=builder):
                output = self.outputs / builder

                def cancel(child):
                    self.assert_payload(builder, output)
                    os.killpg(child.pid, signal.SIGTERM)

                result = self.invoke(builder, [*self.inputs_for(builder), output], output, on_ready=cancel,
                                     BLOCK_PHASE="sync-parent")
                self.assert_result(result, 143)
                self.assertNotIn("Built deterministic", result[1])
                self.assert_payload(builder, output)

    def test_failure_allows_retry_at_the_same_destination(self):
        for builder, phase in ((STAR, "import-hyg"), (COMPOSED, "compose")):
            with self.subTest(builder=builder):
                output = self.outputs / builder
                args = [*self.inputs_for(builder), output]
                result = self.invoke(builder, args, output, FAIL_PHASE=phase, FAIL_STATUS="63", CLEANUP_STATUS="64")
                self.assert_result(result, 63)
                self.assertIn("injected failure in cleanup", result[2])
                self.assertFalse(output.exists())
                result = self.invoke(builder, args, output)
                self.assert_success_protocol(result, builder, output)
                self.assert_payload(builder, output)


if __name__ == "__main__":
    unittest.main()
