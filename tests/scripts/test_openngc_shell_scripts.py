"""Offline contracts for the shared catalog helpers and the standalone OpenNGC recipe."""

from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import unittest


CATALOG = Path(__file__).resolve().parents[2] / "scripts" / "catalog"
FETCH = "fetch-openngc-inputs.sh"
BUILD = "build-openngc.sh"
COMMON = "catalog-common.sh"
BUNDLE = "openngc-v20260501-p6-s5-r1.bundle"
COMMIT = "36cb178a0f69dba8bfc03a99c10512831edf1c6b"
URL = "https://github.com/mattiaverga/OpenNGC"
GIT_OPTIONS = ["-c", "protocol.allow=never", "-c", "protocol.https.allow=always",
               "-c", "advice.detachedHead=false"]
VERSION = "3.45.1 offline fixture"
CREATE = "CREATE TABLE catalog_metadata (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL) WITHOUT ROWID;"
TRANSFORM_QUERY = "SELECT group_concat(id || '|' || count || '|' || subjects, char(10) ORDER BY ordinal) FROM build_transformations;"
METADATA = """.bail on
PRAGMA secure_delete=ON;
INSERT INTO catalog_metadata VALUES
 ('name','OpenNGC v20260501'), ('catalog_version','v20260501'),
 ('schema_version','5'), ('preprocessing_version','6'),
 ('source_url','https://github.com/mattiaverga/OpenNGC'), ('license','CC BY-SA 4.0');
PRAGMA user_version=5;
VACUUM;
"""
PRAGMA = ["-batch", "-noheader", ":memory:", "PRAGMA secure_delete;"]
SCALAR = ["-batch", "-noheader", "-readonly"]
MEMORY = ["-batch", "-noheader", ":memory:"]
SIGNALS = (signal.SIGHUP, signal.SIGINT, signal.SIGTERM)
# Real source verification and staging run on tiny synthetic catalogs. Only these
# fixture byte identities stand in for the two large, approved upstream files.
CSV = [("NGC.csv", 3876288, "840fe0c9ee1332e551b2e722a0e92726cd7b157914a3d2177602832aadd3aa9e"),
       ("addendum.csv", 17484, "1d8f0914e643ada325a5a94d88d8fefad6a4937a2f77cc34f21483af22b11983")]
OUTLINE = "outlines/objects/M42_lv1.txt"

# The process under test sees an allowlisted PATH. These programs never invoke
# external commands. Record argv as JSON so whitespace and delimiters survive.
TOOL = r'''
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import sys

name = Path(sys.argv[0]).name
args = sys.argv[1:]
env = os.environ
root = Path(env["FIXTURE_ROOT"])
config = json.loads((root / "settings").read_text())
event = {"tool": name, "args": args, "cwd": os.getcwd()}
data = b""
if (name == "sha256sum" and not args) or (name == "sqlite3" and len(args) == 2):
    data = sys.stdin.buffer.read()
if name == "sqlite3" and len(args) == 2:
    event["sql"] = data.decode()
if name == "git":
    event["local_git"] = {key: env[key] for key in config.get("local_git", []) if key in env}
    event["config"] = [env.get(key) for key in ("GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM",
                       "GIT_CONFIG_NOSYSTEM", "GIT_TERMINAL_PROMPT")]
with (root / "events").open("a") as stream:
    print(json.dumps(event), file=stream)

def unsupported():
    sys.exit(f"unexpected {name} invocation: {args!r}")

if name == "git":
    # Include failed invocations in the trace and refuse unrecognized operations.
    phase = next((x for x in args if x in ("init", "fetch", "rev-parse", "checkout")), "")
elif name == "sqlite3":
    if args == ["--version"]:
        phase = "version"
    elif args == ["-batch", "-noheader", ":memory:", "PRAGMA secure_delete;"]:
        phase = "pragma"
    elif len(args) == 3:
        phase = "create"
    elif b"CREATE TABLE source_openngc_ngc" in data:
        phase = "compose"
    elif b"DROP TABLE build_transformations" in data:
        phase = "finish"
    elif data:
        phase = "metadata"
    else:
        phase = "query"
elif name == "sha256sum":
    phase = "check" if "--check" in args else "hash"
else:
    phase = name
if config.get("pause") == phase:
    # The foreground tool finishes normally after the group is signalled. This
    # makes the exit status and cleanup a property of the script's own traps.
    watched = {signal.SIGHUP, signal.SIGINT, signal.SIGTERM}
    signal.pthread_sigmask(signal.SIG_BLOCK, watched)
    (root / "ready").touch()
    signal.sigwait(watched)
if config.get("fail") == phase and ("fail_arg" not in config or args[-1] == config["fail_arg"]):
    if phase == "python3":
        partial = Path(args[2]) / "partial"
        partial.parent.mkdir()
        partial.write_text("unfinished package")
        partial.chmod(0o444)
    sys.stdout.write(config.get("partial", ""))
    print(f"injected {phase} failure", file=sys.stderr)
    sys.exit(47)

if name == "realpath":
    path = Path(args[-1])
    if args[:-1] != ["-e", "--"] and args[:-1] != ["-m", "--"] and args[:-1] != ["--"]:
        unsupported()
    print(path.resolve(strict="-e" in args))
elif name == "mktemp" and args[0] == "-d":
    template = args[-1]
    assert template.endswith(".XXXXXX")
    path = template[:-6] + "123456"
    os.mkdir(path, 0o700)
    if config.get("interrupt_allocation"):
        # Deliver TERM after the directory exists, before its name is returned.
        os.killpg(os.getpgrp(), signal.SIGTERM)
    print(path)
elif name == "git":
    if phase == "init":
        Path(args[-1]).mkdir()
    elif phase == "checkout":
        checkout = Path(args[args.index("-C") + 1])
        shutil.copytree(root / "source", checkout, dirs_exist_ok=True)
        (checkout / "unretained").touch()
    elif phase == "rev-parse":
        print(config["commit"])
    elif phase != "fetch":
        unsupported()
elif name == "find" and args[1:] == ["-mindepth", "1", "-maxdepth", "1", "-printf", "%y %f\\n"]:
    for child in Path(args[0]).iterdir():
        kind = "l" if child.is_symlink() else "f" if child.is_file() else "d"
        print(kind, child.name)
elif name == "sha256sum":
    if args[:3] == ["--check", "--strict", "--quiet"]:
        for row in Path(args[3]).read_text().splitlines():
            digest, filename = row.split("  ", 1)
            if hashlib.sha256(Path(filename).read_bytes()).hexdigest() != digest:
                sys.exit(1)
    else:
        if args:
            data = sys.stdin.buffer.read() if args[-1] == "-" else Path(args[-1]).read_bytes()
        digest = hashlib.sha256(data).hexdigest()
        print(config["digests"].get(digest, digest), " -")
elif name == "sqlite3":
    if phase == "version":
        print(config["version"])
    elif phase == "pragma":
        print(config.get("pragma", 1))
    elif phase == "create":
        Path(args[1]).write_bytes(b"standalone database")
    elif phase == "query":
        print(config["queries"][args[-1]])
    elif phase not in ("compose", "finish", "metadata"):
        unsupported()
elif name == "python3" and len(args) == 3 and Path(args[0]).name == "package-openngc.py":
    bundle = Path(args[2])
    bundle.mkdir()
    shutil.copyfile(args[1], bundle / "openngc.sqlite")
elif name == "mv":
    source, dest = map(Path, args[-2:])
    if "-Tn" in args or "-T" in args:
        if config.get("race"):
            dest.mkdir()
            (root / "concurrent-inode").write_text(str(dest.stat().st_ino))
        if "-Tn" in args and os.path.lexists(dest):
            sys.exit(0)  # GNU mv -n can skip a destination successfully.
    source.rename(dest)
elif name == "sync" and args[0] == "-f":
    if config.get("fail_parent_sync") and args[-1] == ".":
        sys.exit(48)
elif name == "wc" and args == ["-c"]:
    print(len(sys.stdin.buffer.read()))
else:
    unsupported()
'''


def reset_signals():
    for sig in SIGNALS:
        signal.signal(sig, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, set(SIGNALS))


class OpenNgcContracts(unittest.TestCase):
    def setUp(self):
        scratch = Path(tempfile.mkdtemp(prefix="openngc contract "))
        self.root = scratch.resolve()
        self.addCleanup(self.remove_scratch)
        self.bin = self.root / "bin"
        self.bin.mkdir()
        self.bash = os.environ.get("OPENNGC_TEST_BASH", shutil.which("bash"))
        self.catalog = self.root / "scripts/catalog"
        self.catalog.mkdir(parents=True)
        for name in (FETCH, BUILD, COMMON, "hyg-v44-common.sh", "hyg-v44-openngc-common.sh",
                     "package-openngc.py"):
            shutil.copyfile(CATALOG / name, self.catalog / name)
        # Substitute just the 379-name outline inventory. Both entry points still
        # run the real staging, checksum, SQL generation and transformation checks.
        with (self.catalog / "hyg-v44-openngc-common.sh").open("a") as library:
            library.write('\nhygngc_load_outline_names() { HYGNGC_OUTLINE_NAMES=(M42_lv1.txt); }\n')
        self.source = self.root / "source"
        (self.source / "database_files").mkdir(parents=True)
        (self.source / OUTLINE).parent.mkdir(parents=True)
        (self.source / OUTLINE).write_bytes(b"fixture outline\n")
        outline_digest = hashlib.sha256((self.source / OUTLINE).read_bytes()).hexdigest()
        self.listing = self.catalog / "openngc-v20260501-outlines.sha256"
        self.listing.write_text(f"{outline_digest}  {OUTLINE}\n")
        self.parent = self.root / """bundle's [parent] "quoted" \\test"""
        self.parent.mkdir()
        self.output = self.parent / "output"
        self.config = {"commit": COMMIT, "version": VERSION, "digests": {}, "queries": {}}
        for filename, length, pin in CSV:
            path = self.source / "database_files" / filename
            with path.open("wb") as stream:
                stream.write(filename.encode())
                stream.truncate(length)
            self.config["digests"][hashlib.sha256(path.read_bytes()).hexdigest()] = pin
        registry_path = CATALOG.parents[1] / "src/HVO.SkyMonitor.Catalog.Sqlite/ApprovedCatalogSpecifications.json"
        registry = json.loads(registry_path.read_text())
        spec = next(s for s in registry["specifications"] if s["catalogId"] == "openngc-production")
        rows = spec["transformations"]
        self.config["queries"][TRANSFORM_QUERY] = "\n".join(
            f"{row['id']}|{row['count']}|{';'.join(row['subjects'])}" for row in rows)
        for tool in ("git", "curl", "sha256sum", "sqlite3", "python3", "realpath", "mktemp", "find", "mv", "sync", "wc"):
            path = self.bin / tool
            path.write_text(f"#!{sys.executable} -S\n" + TOOL)
            path.chmod(0o755)
        for tool in ("cat", "chmod", "cp", "dirname", "mkdir", "rm", "sort"):
            (self.bin / tool).symlink_to(shutil.which(tool))
        (self.bin / "bash").symlink_to(self.bash)
        shadow = self.root / "shadow"
        (shadow / "scripts/catalog").mkdir(parents=True)
        self.env = {"PATH": str(self.bin), "HOME": str(self.root), "LC_ALL": "C",
                    "CDPATH": "", "FIXTURE_ROOT": str(self.root), "TMPDIR": str(scratch),
                    "PYTHONDONTWRITEBYTECODE": "1", "PYTHONWARNINGS": "error"}
        # Apple's Python locates its standard-library bytecode under HOME. Keep
        # that cache readable while the commands use an isolated, disposable home.
        if sys.pycache_prefix:
            self.env["PYTHONPYCACHEPREFIX"] = sys.pycache_prefix
        self.sqlite = self.bin / "sqlite3"
        sqlite_digest = hashlib.sha256(self.sqlite.read_bytes()).hexdigest()
        self.identity = f'catalog sqlite3: path={self.sqlite} version="{VERSION}" sha256={sqlite_digest} secure_delete=1\n'
        self.identity_calls = [("realpath", ["-e", "--", str(self.sqlite)]), ("sqlite3", ["--version"]),
                               ("sha256sum", []), ("sqlite3", PRAGMA), ("sqlite3", ["--version"])]

    def remove_scratch(self):
        shutil.rmtree(self.root)
        self.assertFalse(self.root.exists())

    @contextmanager
    def launch(self, *args):
        (self.root / "settings").write_text(json.dumps(self.config))
        (self.root / "events").write_text("")
        with subprocess.Popen([self.bash, *args], cwd=self.root, env=self.env, stdin=subprocess.DEVNULL,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, encoding="utf-8",
                              preexec_fn=reset_signals, start_new_session=True) as proc:
            try:
                yield proc
                with self.assertRaises(ProcessLookupError):
                    os.killpg(proc.pid, 0)
            except BaseException:
                # Reap a timed-out test and its foreground tool before deleting the fixture.
                try:
                    os.killpg(proc.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                proc.communicate(timeout=5)
                raise

    def run_bash(self, *args):
        with self.launch(*args) as proc:
            stdout, stderr = proc.communicate(timeout=15)
            return subprocess.CompletedProcess(proc.args, proc.returncode, stdout, stderr)

    def cli(self, name, *args):
        # A relative entry point exercises CDPATH when locating the library.
        return self.run_bash(f"scripts/catalog/{name}", *args)

    def helper(self, script, *args):
        return self.run_bash("-c", 'set -uo pipefail; source "$0"; IFS=:; ' + script,
                             str(self.catalog / COMMON), *args)

    def expect(self, result, status=0, stdout="", stderr=""):
        self.assertEqual((result.returncode, result.stdout, result.stderr), (status, stdout, stderr))

    def events(self):
        return [json.loads(line) for line in (self.root / "events").read_text().splitlines()]

    def calls(self):
        return [(e["tool"], e["args"]) for e in self.events()]

    def arguments(self, name, output):
        return ["--openngc-source", str(self.source), str(output)] if name == BUILD else [str(output)]

    def assert_parent(self, *expected):
        self.assertEqual(sorted(p.name for p in self.parent.iterdir()), sorted(expected))

    def test_help_and_invalid_arguments_have_no_side_effects(self):
        for name, synopsis in ((FETCH, "OUTPUT_DIRECTORY"), (BUILD, "--openngc-source PINNED_CHECKOUT OUTPUT_DIRECTORY")):
            usage = f"Usage: scripts/catalog/{name} {synopsis}\n"
            invalid = [[], [""], ["--"], ["--unknown"], ["--help", "extra"], ["one", "two"]]
            if name == FETCH:
                invalid += [["--", ""], ["--", "one", "two"]]
            else:
                invalid += [["--openngc-source"], ["--openngc-source", "src"],
                            ["--openngc-source", "", "out"], ["--openngc-source", "src", ""],
                            ["--openngc-source", "--bad", "out"], ["--openngc-source", "src", "--bad"],
                            ["--openngc-source", "src", "--"], ["--openngc-source", "src", "out", "extra"]]
            for args, code in [(["--help"], 0), (["-h"], 0)] + [(a, 2) for a in invalid]:
                with self.subTest(name=name, args=args):
                    self.expect(self.cli(name, *args), code, stderr=usage)
                    self.assertEqual(self.calls(), [])
        self.assert_parent()

    def test_file_helpers_status_hashes_and_nondefault_ifs(self):
        blob = self.root / "-"
        blob.write_bytes(b"contents")
        digest = hashlib.sha256(blob.read_bytes()).hexdigest()
        self.expect(self.helper('hyg_verify_file "$1" 8 "$2" payload && hyg_sha256 "$1"', "-", digest), stdout=digest + "\n")
        self.assertEqual(self.calls(), [("wc", ["-c"]), ("sha256sum", []), ("sha256sum", [])])
        self.expect(self.helper('hyg_fail first second'), 1, stderr="catalog error: first second\n")
        self.expect(self.helper('if hyg_require_commands missing_fixture_tool printf; then exit 9; fi; exit "$HYG_VALIDATION_FAILED"'),
                    1, stderr="catalog error: missing required command: missing_fixture_tool\n")
        self.expect(self.helper('hyg_require_commands printf sqlite3'))

    def test_file_refusals_and_subprocess_status_in_conditional_callers(self):
        blob = self.root / "payload"
        blob.write_bytes(b"x")
        (self.root / "linked").symlink_to(blob)
        for path in ("absent", "linked"):
            with self.subTest(path=path):
                self.expect(self.helper('hyg_verify_file "$1" 0 "" sample', path), 1,
                            stderr=f"catalog error: sample is missing or is not a regular file: {path}\n")
                self.assertEqual(self.calls(), [])
        digest = hashlib.sha256(b"x").hexdigest()
        self.expect(self.helper('hyg_verify_file payload 2 "$1" sample', digest), 1,
                    stderr="catalog error: sample byte length does not match its manifest\n")
        self.expect(self.helper('hyg_verify_file payload 1 bad sample'), 1,
                    stderr="catalog error: sample SHA-256 does not match its manifest\n")
        for phase, function, partial in (("hash", "hyg_sha256 payload", digest), ("wc", "hyg_file_length payload", "1"),
                                         ("version", "hyg_check_sqlite_version", VERSION)):
            with self.subTest(phase=phase):
                self.config.update(fail=phase, partial=partial)
                self.expect(self.helper(f'if {function}; then exit 9; else exit $?; fi'), 47,
                            stderr=f"injected {phase} failure\n")

    def test_sqlite_identity_fails_closed(self):
        self.expect(self.helper("hyg_print_sqlite_identity"), stdout=self.identity)
        self.assertEqual(self.calls(), self.identity_calls[:-1])
        for phase, message in (("version", f"{self.sqlite} --version failed"),
                               ("pragma", f"{self.sqlite} cannot report PRAGMA secure_delete"),
                               ("hash", f"cannot read {self.sqlite}"),
                               ("realpath", f"{self.sqlite} does not resolve to a file")):
            with self.subTest(phase=phase):
                self.config.update(fail=phase, partial="a" * 64)
                stderr = ("injected hash failure\n" if phase == "hash" else "") + f"catalog error: cannot identify sqlite3: {message}\n"
                self.expect(self.helper("hyg_print_sqlite_identity"), 1, stderr=stderr)

    def test_sqlite_identity_requires_one_line_even_at_end_of_output(self):
        for key, value, message in (
                ("version", VERSION + "\n", f"{self.sqlite} --version did not print exactly one line"),
                ("pragma", "1\n", "PRAGMA secure_delete returned '1\n', expected 0, 1 or 2")):
            with self.subTest(key=key):
                self.config[key] = value
                self.expect(self.helper("hyg_print_sqlite_identity"), 1,
                            stderr=f"catalog error: cannot identify sqlite3: {message}\n")
                self.config[key] = VERSION if key == "version" else 1
        target = self.root / "sqlite binary\n"
        self.sqlite.rename(target)
        self.sqlite.symlink_to(target)
        self.expect(self.helper("hyg_print_sqlite_identity"), 1,
                    stderr="catalog error: cannot identify sqlite3: its path contains a control character\n")
        self.assertEqual(self.calls(), [("realpath", ["-e", "--", str(self.sqlite)])])

    def test_database_invariants_keep_command_status_and_accumulate_findings(self):
        queries = ["SELECT count(*) FROM celestial_objects WHERE id = '0' OR lower(trim(display_name)) = 'sol';",
                   "SELECT count(*) FROM (SELECT id FROM celestial_objects GROUP BY id HAVING count(*) != 1);",
                   "SELECT count(*) FROM (SELECT hipparcos_id FROM celestial_objects WHERE hipparcos_id IS NOT NULL "
                   "AND trim(hipparcos_id) != '' GROUP BY hipparcos_id HAVING count(*) != 1);"]
        self.config["queries"].update(dict.fromkeys(queries, "0"))
        script = ('if hyg_validate_database_invariants -db; then rc=0; else rc=$?; fi; '
                  'printf "%s\\n" "$HYG_VALIDATION_FAILED"; exit "$rc"')
        calls = [("sqlite3", SCALAR + ["./-db", q]) for q in queries]
        self.expect(self.helper(script), stdout="0\n")
        self.assertEqual(self.calls(), calls)
        self.config.update(fail="query", fail_arg=queries[0], partial="0")
        self.expect(self.helper(script), 47, "1\n", "injected query failure\n")
        self.assertEqual(self.calls(), calls)
        del self.config["fail"]
        self.config["queries"].update({queries[0]: "1", queries[1]: "1"})
        self.expect(self.helper(script), 1, "1\n",
                    "catalog error: catalog database contains Sol\ncatalog error: catalog database contains duplicate object IDs\n")
        self.assertEqual(self.calls(), calls)

    def test_exact_manifest_value_preserves_trailing_newlines(self):
        prefix = "WITH input(document) AS (SELECT CAST(readfile('manifest') AS TEXT)) "
        kind = prefix + "SELECT json_type(document, '$.name') FROM input;"
        value = prefix + "SELECT json_extract(document, '$.name') FROM input;"
        self.config["queries"].update({kind: "text", value: "catalog name\n"})
        script = 'hyg_json_exact manifest "$1" text "$2"'
        self.expect(self.helper(script, "$.name", "catalog name"), 1,
                    stderr="catalog error: bundle manifest has an incompatible value for $.name\n")
        self.expect(self.helper(script, "$.name", "catalog name\n"))
        self.assertEqual(self.calls(), [("sqlite3", MEMORY + [kind]), ("sqlite3", MEMORY + [value])])

    def test_sql_and_manifest_helpers(self):
        manifest = self.root / "bundle's [manifest]"
        manifest.write_text("{}")
        path = "$.a'b"
        prefix = "WITH input(document) AS (SELECT CAST(readfile('" + str(manifest).replace("'", "''") + "') AS TEXT)) "
        valid = "SELECT json_valid(document) FROM input;"
        duplicate = "SELECT count(*) FROM (SELECT parent, key FROM input, json_tree(document) WHERE key IS NOT NULL GROUP BY parent, key HAVING count(*) > 1);"
        kind = "SELECT json_type(document, '$.a''b') FROM input;"
        value = "SELECT json_extract(document, '$.a''b') FROM input;"
        keys = "SELECT group_concat(key, ',') FROM (SELECT key FROM input, json_each(document, '$.a''b') ORDER BY key);"
        queries = self.config["queries"]
        queries.update({prefix + valid: "1", prefix + duplicate: "0", prefix + kind: "object",
                        prefix + value: "{}", prefix + keys: "a,b"})
        self.expect(self.helper('set -e; hyg_validate_manifest_document "$1"; hyg_json_exact "$1" "$2" object "{}"; '
                                'hyg_json_exact_keys "$1" "$2" a,b', manifest, path))
        self.assertEqual(self.calls(), [("wc", ["-c"])] +
                         [("sqlite3", MEMORY + [prefix + sql]) for sql in (valid, duplicate, kind, value, kind, keys)])
        for sql, reply, diagnostic in ((valid, "0", "bundle manifest is malformed JSON"),
                                       (duplicate, "2", "bundle manifest contains duplicate properties")):
            with self.subTest(sql=sql):
                previous = queries[prefix + sql]
                queries[prefix + sql] = reply
                self.expect(self.helper('hyg_validate_manifest_document "$1"', manifest), 1, stderr=f"catalog error: {diagnostic}\n")
                queries[prefix + sql] = previous
        self.expect(self.helper('hyg_json_exact "$@"', manifest, path, "text", "{}"), 1,
                    stderr=f"catalog error: bundle manifest has an invalid type for {path}\n")
        queries[prefix + kind] = "null"
        self.expect(self.helper('hyg_json_exact_keys "$@"', manifest, path, "a,b"), 1,
                    stderr=f"catalog error: bundle manifest property {path} must be an object\n")
        queries[prefix + kind] = "object"
        self.config.update(fail="query", partial="1")
        self.expect(self.helper('if hyg_validate_manifest_document "$1"; then exit 9; else r=$?; fi; '
                                '[[ $HYG_VALIDATION_FAILED == 1 ]] && exit "$r"', manifest),
                    47, stderr="injected query failure\n")
        self.config.pop("fail")
        manifest.write_bytes(b" " * 65537)
        self.expect(self.helper('hyg_validate_manifest_document "$1"', manifest), 1,
                    stderr="catalog error: bundle manifest exceeds the maximum byte length\n")
        self.assertEqual(self.calls(), [("wc", ["-c"])])

    def test_existing_destinations_traversal_and_source_links(self):
        dangling = self.parent / "dangling"
        dangling.symlink_to(self.parent / "absent")
        folder = self.parent / "folder"
        folder.mkdir()
        link = self.parent / "link"
        link.symlink_to(folder)
        regular = self.parent / "regular"
        regular.write_text("owner")
        for name in (FETCH, BUILD):
            stdout = self.identity if name == BUILD else ""
            for path in (regular, folder, link, dangling, str(dangling) + "/./", "/"):
                with self.subTest(name=name, path=path):
                    self.expect(self.cli(name, *self.arguments(name, path)), 1, stdout,
                                "catalog error: output must be a new directory\n")
            path = str(self.parent / "missing/../out")
            self.expect(self.cli(name, *self.arguments(name, path)), 1, stdout,
                        f"catalog error: path must not contain a '..' component: {path}\n")
            self.expect(self.cli(name, *self.arguments(name, dangling / "out")), 1, stdout,
                        f"catalog error: path parent is not a directory: {dangling}\n")
        link.unlink()
        link.symlink_to(self.source)
        for path in (str(link), str(link) + "/./", str(self.parent / "absent"), str(regular)):
            with self.subTest(source=path):
                self.expect(self.cli(BUILD, "--openngc-source", path, self.output), 1, self.identity,
                            f"catalog error: OpenNGC source is missing or is not a directory: {path.rstrip('/.')}\n")
        self.assert_parent("regular", "folder", "link", "dangling")
        self.assertEqual(regular.read_text(), "owner")
        self.assertTrue(dangling.is_symlink())
        self.assertFalse((self.parent / "absent").exists())

    def stage_calls(self, source):
        return [("find", [f"{source}/outlines/objects", "-mindepth", "1", "-maxdepth", "1", "-printf", "%y %f\\n"]),
                ("wc", ["-c"]), ("sha256sum", []), ("wc", ["-c"]), ("sha256sum", []),
                ("sha256sum", ["--check", "--strict", "--quiet", str(self.listing)])]

    def git_calls(self, checkout):
        args = [["init", "--quiet", checkout], ["-C", checkout, "fetch", "--quiet", "--depth", "1", URL, COMMIT],
                ["-C", checkout, "rev-parse", "--verify", "FETCH_HEAD^{commit}"],
                ["-C", checkout, "checkout", "--quiet", "--detach", "FETCH_HEAD"]]
        return [("git", GIT_OPTIONS + a) for a in args]

    def test_fetch_exact_pins_protocol_and_published_tree(self):
        self.env["CDPATH"] = str(self.root / "shadow")
        for key in ("GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM", "GIT_CONFIG_NOSYSTEM", "GIT_TERMINAL_PROMPT"):
            self.env[key] = "ambient"
        self.config["local_git"] = ["GIT_DIR", "GIT_INDEX_FILE", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT",
                                    "GIT_TEMPLATE_DIR", "GIT_ALLOW_PROTOCOL"]
        for key in self.config["local_git"]:
            self.env[key] = "ambient"
        alias = Path(self.env["TMPDIR"]) / "temp alias"
        alias.symlink_to(self.parent, target_is_directory=True)
        out = alias / "nested" / "verified"
        self.expect(self.cli(FETCH, str(out) + "///"), stdout="Verified pinned public OpenNGC inputs.\n")
        staging = "./.openngc-fetch.123456"
        checkout = f"{staging}/checkout"
        verified = f"{staging}/verified"
        calls = [("mktemp", ["-d", "--", "./.openngc-fetch.XXXXXX"])] + self.git_calls(checkout)
        self.assertEqual(self.calls(), calls + self.stage_calls(checkout) + [("mv", ["-Tn", "--", verified, "./verified"])])
        for event in self.events():
            if event["tool"] == "git":
                self.assertEqual(event["config"], ["/dev/null", "/dev/null", "1", "0"])
                self.assertEqual(event["local_git"], {})
                self.assertEqual(event["cwd"], str(out.parent.resolve()))
        self.assertEqual(sorted(p.relative_to(out).as_posix() for p in out.rglob("*") if p.is_file()),
                         ["database_files/NGC.csv", "database_files/addendum.csv", OUTLINE])
        for path in self.source.rglob("*"):
            if path.is_file():
                self.assertEqual((out / path.relative_to(self.source)).read_bytes(), path.read_bytes())
        self.assertEqual(list(out.parent.iterdir()), [out])
        self.assertEqual(out.stat().st_mode & 0o777, 0o755)

    def test_build_exact_sql_package_and_publication(self):
        self.env["CDPATH"] = str(self.root / "shadow")
        startup = self.root / "bash startup"
        startup.write_text("IFS=:\n")
        self.env["BASH_ENV"] = str(startup)
        self.expect(self.cli(BUILD, "--openngc-source", self.source, self.output),
                    stdout=self.identity + "Built verified standalone OpenNGC bundle.\n")
        staging = "./.openngc.123456"
        db = f"{staging}/openngc.sqlite"
        bundle = f"{staging}/bundle"
        expected = self.identity_calls + [("mktemp", ["-d", "--", "./.openngc.XXXXXX"])]
        expected += self.stage_calls(str(self.source))
        expected += [("sqlite3", ["-batch", db, CREATE]), ("sqlite3", ["-batch", db]),
                     ("sqlite3", SCALAR + [db, TRANSFORM_QUERY]), ("sqlite3", ["-batch", db]),
                     ("sqlite3", ["-batch", db]), ("python3", [str(self.catalog / "package-openngc.py"), db, bundle]),
                     ("mv", ["--", bundle, f"{staging}/{BUNDLE}"]), ("sync", ["-f", "--", staging]),
                     ("mv", ["-Tn", "--", staging, "./output"]), ("sync", ["-f", "--", "."])]
        self.assertEqual(self.calls(), expected)
        compose, finish, metadata = [e["sql"] for e in self.events() if "sql" in e]
        self.assertEqual([line for line in compose.splitlines() if line.startswith(".import")], [
            f'.import --skip 1 "{staging}/inputs/database_files/NGC.csv" source_openngc_ngc',
            f'.import --skip 1 "{staging}/inputs/database_files/addendum.csv" source_openngc_addendum',
            f'.import --skip 1 "{staging}/inputs/{OUTLINE}" source_outline_file'])
        self.assertIn("DROP TABLE build_transformations;", finish.splitlines())
        self.assertEqual(metadata, METADATA)
        self.assert_parent("output")
        self.assertEqual(list(self.output.iterdir()), [self.output / BUNDLE])
        self.assertEqual(self.output.stat().st_mode & 0o777, 0o700)
        self.assertEqual((self.output / BUNDLE / "openngc.sqlite").read_bytes(), b"standalone database")

    def test_option_terminator_and_literal_special_paths(self):
        for name in (FETCH, BUILD):
            with self.subTest(name=name):
                out = "-new [dir]$'\n"
                args = ["--", out]
                if name == BUILD:
                    args = ["--openngc-source", "source"] + args
                stdout = (self.identity + "Built verified standalone OpenNGC bundle.\n"
                          if name == BUILD else "Verified pinned public OpenNGC inputs.\n")
                self.expect(self.cli(name, *args), stdout=stdout)
                self.assertTrue((self.root / out).is_dir())
                self.assertFalse((self.root / out.rstrip()).exists())
                shutil.rmtree(self.root / out)

    def test_missing_tools_stop_before_staging(self):
        for name, tool in ((FETCH, "git"), (BUILD, "python3")):
            with self.subTest(name=name):
                (self.bin / tool).unlink()
                self.expect(self.cli(name, *self.arguments(name, self.output)), 1,
                            stderr=f"catalog error: missing required command: {tool}\n")
                self.assertEqual(self.calls(), [])
                self.assert_parent()

    def test_interrupt_during_directory_allocation(self):
        self.config["interrupt_allocation"] = True
        for name in (FETCH, BUILD):
            with self.subTest(name=name):
                self.expect(self.cli(name, *self.arguments(name, self.output)), 143, self.identity if name == BUILD else "")
                self.assert_parent()

    def test_failed_allocation_never_owns_the_path_it_printed(self):
        owner = self.parent / "already here"
        owner.mkdir()
        marker = owner / "marker"
        marker.write_text("original")
        self.config.update(fail="mktemp", partial=str(owner))
        for name in (FETCH, BUILD):
            with self.subTest(name=name):
                self.expect(self.cli(name, *self.arguments(name, self.output)), 47,
                            self.identity if name == BUILD else "", "injected mktemp failure\n")
                self.assert_parent("already here")
                self.assertEqual(marker.read_text(), "original")

    def test_fetch_failure_status_and_cleanup(self):
        for phase in ("mktemp", "init", "fetch", "rev-parse", "checkout", "mv"):
            with self.subTest(phase=phase):
                # A failing rev-parse can still have printed the expected bytes.
                self.config.update(fail=phase, partial=COMMIT if phase == "rev-parse" else "")
                self.expect(self.cli(FETCH, self.output), 47, stderr=f"injected {phase} failure\n")
                self.assert_parent()
        self.config.pop("fail")
        self.config["commit"] = "0" * 40
        self.expect(self.cli(FETCH, self.output), 1, stderr="catalog error: unexpected source commit\n")
        self.assertEqual(self.calls()[-1], self.git_calls("./.openngc-fetch.123456/checkout")[2])
        self.assert_parent()

    def test_corrupt_inputs_are_never_published(self):
        (self.source / OUTLINE).write_bytes(b"wrong")
        for name in (FETCH, BUILD):
            with self.subTest(name=name):
                self.expect(self.cli(name, *self.arguments(name, self.output)), 1, self.identity if name == BUILD else "",
                            "catalog error: OpenNGC outline files do not match the committed listing\n")
                self.assert_parent()

    def test_csv_and_transformation_mismatches_stop_the_build(self):
        path = self.source / "database_files" / "addendum.csv"
        original = path.read_bytes()
        for contents, message in ((b"x", "byte length"), (b"x" * len(original), "SHA-256")):
            with self.subTest(message=message):
                path.write_bytes(contents)
                self.expect(self.cli(BUILD, *self.arguments(BUILD, self.output)), 1, self.identity,
                            f"catalog error: OpenNGC addendum.csv {message} does not match its manifest\n")
                self.assert_parent()
        path.write_bytes(original)
        expected = self.config["queries"][TRANSFORM_QUERY]
        self.config["queries"][TRANSFORM_QUERY] = "wrong"
        self.expect(self.cli(BUILD, *self.arguments(BUILD, self.output)), 1, self.identity,
                    f"catalog error: recorded transformations: found 'wrong', expected '{expected}'\n")
        self.assert_parent()

    def test_build_failure_status_cleanup_and_retry(self):
        for phase in ("create", "compose", "query", "finish", "metadata", "python3", "sync"):
            with self.subTest(phase=phase):
                self.config["fail"] = phase
                # The shared composer owns the public diagnostic for a rejected SQL program.
                stderr = f"injected {phase} failure\n"
                if phase == "compose":
                    stderr += "catalog error: sqlite3 failed to compose the catalog database\n"
                self.expect(self.cli(BUILD, *self.arguments(BUILD, self.output)), 1 if phase == "compose" else 47, self.identity, stderr)
                self.assert_parent()
        self.config.pop("fail")
        self.config["fail_parent_sync"] = True
        self.expect(self.cli(BUILD, *self.arguments(BUILD, self.output)), 48, self.identity)
        self.assert_parent("output")
        self.assertEqual((self.output / BUNDLE / "openngc.sqlite").read_bytes(), b"standalone database")

    def test_wrong_version_precedes_build_and_refuses_publication(self):
        self.config["version"] = "9.9.9 incompatible"
        self.expect(self.cli(BUILD, *self.arguments(BUILD, self.output)), 1,
                    self.identity.replace(VERSION, self.config["version"]), "catalog error: sqlite3 3.45.1 is required; found 9.9.9\n")
        self.assertEqual(self.calls(), self.identity_calls)
        self.assert_parent()

    def test_concurrent_empty_destination_survives_publication(self):
        self.config["race"] = True
        for name in (FETCH, BUILD):
            with self.subTest(name=name):
                self.expect(self.cli(name, *self.arguments(name, self.output)), 1, self.identity if name == BUILD else "",
                            "catalog error: output must be a new directory\n")
                self.assert_parent("output")
                self.assertEqual(self.output.stat().st_ino, int((self.root / "concurrent-inode").read_text()))
                self.assertEqual(list(self.output.iterdir()), [])
                shutil.rmtree(self.output)

    def test_signals_remove_staging_and_reap_subprocesses(self):
        ready = self.root / "ready"
        for name, phase in ((FETCH, "fetch"), (BUILD, "python3")):
            for sig in SIGNALS:
                with self.subTest(name=name, signal=sig.name):
                    self.config["pause"] = phase
                    ready.unlink(missing_ok=True)
                    with self.launch(f"scripts/catalog/{name}", *self.arguments(name, self.output)) as proc:
                        deadline = time.monotonic() + 8
                        while not ready.exists() and proc.poll() is None and time.monotonic() < deadline:
                            time.sleep(0.01)
                        if not ready.exists():
                            self.fail(f"{phase} did not reach signal checkpoint (status {proc.poll()})")
                        os.killpg(proc.pid, sig)
                        stdout, stderr = proc.communicate(timeout=5)
                        self.assertEqual(proc.returncode, 128 + sig)
                        self.assertEqual(stdout, self.identity if name == BUILD else "")
                        self.assertEqual(stderr, "")
                    self.assert_parent()


if __name__ == "__main__":
    unittest.main()
