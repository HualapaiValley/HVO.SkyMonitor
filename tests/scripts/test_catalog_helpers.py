"""Offline contracts for the catalog helper entrypoints."""

import hashlib
import json
import os
from pathlib import Path
import shlex
import shutil
import stat
import sys

D3 = "build-d3-constellation-topology.sh"
INSTALLER = "install-sqlite-3.45.1.sh"
HYG = "prepare-hyg-v44-contracts.sh"
HYG_BUILD = "build-hyg-v44.sh"
HYG_VERSION = "hyg-v4.4-p4-s3-r1"
HYG_BUILD_LOG = "catalog sqlite3: offline fixture\nbuilt HYG fixture\n"
SQLITE_VERSION = "3.45.1 fixture source ID\n"
SQLITE_ARCHIVE = "sqlite-autoconf-3450100.tar.gz"
SQLITE_URL = "https://www.sqlite.org/2024/sqlite-autoconf-3450100.tar.gz"
SQLITE_LENGTH = 3232682
SQLITE_SHA = "cd9c27841b7a5932c9897651e20b86c701dd740556989b01ca596fcfa3d49a0a"
SQLITE_IDENTITY = f"{SQLITE_SHA}  {SQLITE_ARCHIVE}\n"
ARCHIVE_HEADER = b"offline SQLite source fixture\n"
JSON_PROBE = """SELECT json_extract('{"ready":true}', '$.ready');"""
D3_URL = "https://raw.githubusercontent.com/ofrohn/d3-celestial/v0.7.32/data"
D3_FILES = {
    "constellations.lines.json": (
        "294f66bef5d5cf50b1e17f16d2efa1d97a15131612c68dd935adef6e7373e13c", b"lines fixture\n"
    ),
    "stars.14.json": (
        "8e76cd774d38f8d232cfccfb0b72d6fba5832d36eeff1f514e46c25423e2ecb8", b"stars fixture\n"
    ),
    "generated-topology.tsv": (
        "70c253a00e0909ae0236dec0411afe837ebf8e493b2be7f84373b63c95c91621", b"UMA\t55219\t55203\n"
    ),
}
D3_QUERIES = {
    "SELECT count(*) FROM segments;": "743",
    "SELECT count(*) FROM segments s JOIN stars f ON f.longitude = s.from_longitude AND "
    "f.latitude = s.from_latitude JOIN stars t ON t.longitude = s.to_longitude AND "
    "t.latitude = s.to_latitude;": "743",
    "SELECT count(DISTINCT constellation_id) FROM segments;": "88",
}

# The launcher can also be copied as a regular executable by the fake make/install.
LAUNCHER = """#!/usr/bin/env -S python3 -S
import os
driver = os.environ["CATALOG_TEST_DRIVER"]
with open(driver, "rb") as source:
    exec(compile(source.read(), driver, "exec"), {"__name__": "catalog_fixture_tool"})
"""


# Keep common stubs in Bash to limit interpreter startup during repeated probes.
# The NUL framing preserves whitespace in arguments from either stub.
FAST_LAUNCHER = r"""#!/usr/bin/env bash
set -euo pipefail
tool="${0##*/}"
mask="$(umask)"
printf '%s\0' "$tool" "$0" "$PWD" "$mask" "$TMPDIR" "$LC_ALL" "$CDPATH" "$#" "$@" '' \
    >> "$CATALOG_TEST_ROOT/calls.bin"
last="${!#}"
key="$tool"
if [[ "$tool" == sync ]]; then
    if [[ -f "$last" ]]; then key=sync:file; else key=sync:directory; fi
fi
if [[ "$key" == "${CATALOG_TEST_FAULT_TOOL:-}" ]]; then
    printf '%s' "$CATALOG_TEST_FAULT_STDOUT"
    printf '%s' "$CATALOG_TEST_FAULT_STDERR" >&2
    exit "$CATALOG_TEST_FAULT_STATUS"
fi
case "$tool" in
    stat)
        owner=0
        if [[ "$last" == "${CATALOG_TEST_STAT_OWNER_PATH:-}" ]]; then
            owner="$CATALOG_TEST_STAT_OWNER_UID"
        fi
        if [[ "$last" == "$CATALOG_TEST_ROOT" || "$last" == "$CATALOG_TEST_ROOT/"* ]]; then
            if [[ "$CATALOG_TEST_PLATFORM" == darwin ]]; then
                mode="$(/usr/bin/stat -f '%OLp' -- "$last")"
            else
                mode="$("$CATALOG_TEST_STAT" -c '%a' -- "$last")"
            fi
        else
            # Stand in for the physical root-owned production ancestors.
            [[ "$CATALOG_TEST_ROOT" == "${last%/}/"* ]]
            mode=755
        fi
        case "$2" in
            %u) printf '%s\n' "$owner" ;;
            %a) printf '%s\n' "$mode" ;;
            '%u %a') printf '%s %s\n' "$owner" "$mode" ;;
            *) exit 99 ;;
        esac
        ;;
    mktemp)
        if [[ $# -eq 1 ]]; then
            path="$TMPDIR/tmp.ABC123"
        else
            [[ "$last" == *XXXXXX ]]
            path="${last%XXXXXX}ABC123"
        fi
        mkdir -m 700 -- "$path"
        printf '%s\n' "$path"
        ;;
    jq)
        case "${last##*/}" in
            stars.14.json) [[ "$(<"$last")" == "stars fixture" ]]; printf '0\t0\t55219\n' ;;
            constellations.lines.json) [[ "$(<"$last")" == "lines fixture" ]]; printf 'UMA\t0\t0\t0\t0\n' ;;
            *) exit 99 ;;
        esac
        ;;
    sync) [[ -e "$last" ]] ;;
    nproc) printf '3\n' ;;
    configure) ;;
    *) exit 99 ;;
esac
"""

def write_archive(path, header=ARCHIVE_HEADER, length=SQLITE_LENGTH):
    with path.open("wb") as archive:
        archive.write(header)
        archive.truncate(length)


def run_tool():
    """Model just the external tool behavior used by these scripts."""
    program = Path(sys.argv[0]).absolute()
    tool = program.name
    args = sys.argv[1:]
    sandbox = Path(os.environ["CATALOG_TEST_ROOT"])
    config = json.loads((sandbox / "config.json").read_text())
    cwd = Path.cwd()
    values = [arg for arg in args if arg != "--"]
    key = tool

    def target(value):
        path = Path(value)
        assert path.resolve().is_relative_to(sandbox), (tool, value)
        return path

    def detail(value):
        nonlocal key
        key += ":" + value

    data = b""
    sql = None
    if tool in ("sha256sum", "wc"):
        data = (Path(values[0]).read_bytes() if tool == "sha256sum" and len(values) == 1
                else sys.stdin.buffer.read())
        if "--check" in args:
            detail(Path(data.decode().split("  ", 1)[1].rstrip("\n")).name)
        elif data.startswith(LAUNCHER.encode()):
            detail("cli")
    if tool == "curl":
        detail(Path(args[-1]).name)
    if tool == "sqlite3":
        if program.parent.name == "source":
            detail("built-version" if args == ["--version"] else "built-json")
        elif program.parent.name == "bin" and program.parent != sandbox / "tools":
            if program.parent.parent.name == "sqlite-3.45.1":
                detail("installed-version" if args == ["--version"] else "installed-json")
            else:
                detail("linked-version")
        elif len(args) == (4 if args[:1] == ["-batch"] else 1):
            sql = sys.stdin.read()
            detail("generate")
        else:
            detail("count")

    mask = os.umask(0)
    os.umask(mask)
    fields = [tool, str(program), str(cwd), format(mask, "o"),
              *(os.environ[name] for name in ("TMPDIR", "LC_ALL", "CDPATH")),
              str(len(args)), *args, sql if sql is not None else data.decode() if "--check" in args else ""]
    with (sandbox / "calls.bin").open("ab") as log:
        log.write(("\0".join(fields) + "\0").encode())

    if key == config.get("signal_tool"):
        os.kill(os.getsid(0), config["signal"])
    if key in config.get("faults", {}) and tool != HYG_BUILD:
        status, stdout, stderr = config["faults"][key]
        sys.stdout.write(stdout)
        sys.stderr.write(stderr)
        raise SystemExit(status)

    if tool == "realpath":
        try:
            print(Path(values[-1]).resolve(strict="-e" in args))
        except OSError:
            print("fixture realpath: path does not exist", file=sys.stderr)
            raise SystemExit(1)
    elif tool == "curl":
        output = target(args[-1])
        assert args[-2] == "--output", args
        if output.name == SQLITE_ARCHIVE:
            assert args[-3] == SQLITE_URL, args
            if config.get("archive_symlink"):
                output.symlink_to(sandbox / "local archive.tar.gz")
            else:
                write_archive(output, length=config.get("length", SQLITE_LENGTH))
        else:
            assert args[-3] == f"{D3_URL}/{output.name}", args
            output.write_bytes(D3_FILES[output.name][1])
    elif tool == "sha256sum":
        if "--check" in args:
            digest, filename = data.decode().rstrip("\n").split("  ", 1)
            expected_digest, payload = D3_FILES[Path(filename).name]
            if digest != expected_digest or Path(filename).read_bytes() != payload:
                raise SystemExit(1)
        else:
            fixture_archive = len(data) == SQLITE_LENGTH and data.rstrip(b"\0") == ARCHIVE_HEADER
            digest = SQLITE_SHA if fixture_archive else hashlib.sha256(data).hexdigest()
            print(f"{digest}  {values[0] if values else '-'}")
    elif tool == "sqlite3":
        if sql is not None:
            lines = sql.splitlines()
            for table in ("stars", "segments"):
                line = next(line for line in lines if line.startswith(".import ") and line.endswith(f" {table}"))
                assert Path(shlex.split(line)[1]).is_file(), line
            line = next(line for line in lines if line.startswith(".output "))
            target(shlex.split(line)[1]).write_bytes(D3_FILES["generated-topology.tsv"][1])
        elif args[-1] in D3_QUERIES:
            print(config.get("counts", {}).get(args[-1], D3_QUERIES[args[-1]]))
        elif args == ["--version"]:
            print(SQLITE_VERSION, end="")
        else:
            assert args[-2:] == [":memory:", JSON_PROBE], args
            print("1")
    elif tool == "wc":
        print(f"{len(data):8d}" if config.get("padded_wc") else len(data))
    elif tool == "install":
        if "-d" in args:
            target(values[-1]).mkdir(mode=0o755, parents=True, exist_ok=True)
        else:
            destination = target(values[-1])
            shutil.copyfile(values[-2], destination)
            destination.chmod(int(values[1], 8))
    elif tool == "tar":
        assert Path(args[1]).stat().st_size == SQLITE_LENGTH, args
        configure = target(Path(args[3]) / "configure")
        shutil.copyfile(sandbox / "fast-tool", configure)
        configure.chmod(0o755)
    elif tool == "cc":
        raise AssertionError("the test must never compile")
    elif tool == "make":
        built = target(cwd / "sqlite3")
        if config.get("built_symlink"):
            built.symlink_to(sandbox / "tool")
        else:
            built.write_text(LAUNCHER)
            built.chmod(0o755)
    elif tool == "mv":
        src, dst = map(target, values[-2:])
        if config.get("late_install_root"):
            dst.mkdir()
        if args[0] == "-Tn" and (dst.exists() or dst.is_symlink()):
            return
        if dst.is_dir() and not args[0].startswith("-T"):
            dst /= src.name
        src.replace(dst)
    elif tool == "ln":
        link = target(values[-1])
        if "f" in args[0] and link.is_symlink():
            link.unlink()
        link.symlink_to(target(values[-2]))
    elif tool == "readlink":
        print(Path(values[-1]).resolve(strict=True))
    elif tool == HYG_BUILD:
        build = target(args[-1])
        bundle = build / f"{HYG_VERSION}.bundle"
        bundle.mkdir(parents=True)
        (bundle / "manifest.json").write_text("{}\n")
        (build / "hyg_v44.csv.gz").write_bytes(b"retained source fixture\n")
        status, stdout, stderr = config.get("faults", {}).get(tool, (0, HYG_BUILD_LOG, ""))
        if status or "hyg-validate" in config.get("faults", {}):
            bundle.chmod(0o555)
        sys.stdout.write(stdout)
        sys.stderr.write(stderr)
        raise SystemExit(status)
    elif tool == "hyg-validate":
        assert (target(args[0]) / "manifest.json").read_text() == "{}\n", args
    else:
        raise AssertionError((tool, args))


if __name__ == "catalog_fixture_tool":
    run_tool()
    raise SystemExit(0)

import signal
import subprocess
import tempfile
import unittest

REPO = Path(__file__).resolve().parents[2]
CLEANUP_SIGNALS = (signal.SIGHUP, signal.SIGINT, signal.SIGTERM)


def reset_child_signals():
    # Bash cannot trap signals it inherits as ignored. Clear any inherited mask too.
    for sig in CLEANUP_SIGNALS:
        signal.signal(sig, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, set(CLEANUP_SIGNALS))


class CatalogFixture(unittest.TestCase):
    def setUp(self):
        self.addCleanup(os.umask, os.umask(0o022))
        scratch = Path(tempfile.mkdtemp(prefix="catalog-helpers-"))
        self.root = scratch.resolve()
        self.addCleanup(self.remove_fixture)
        self.addCleanup(self.assert_no_scratch)
        self.maxDiff = None
        for name in ("catalog", "tools", "home", "decoy/catalog", "tmp", "output space"):
            (self.root / name).mkdir(parents=True)
        self.scripts = self.root / "catalog"
        self.tools = self.root / "tools"
        self.output = self.root / "output space"
        self.temp = self.root / "tmp"
        self.set_install_paths(self.root / "local")
        self.archive = self.root / "local archive.tar.gz"
        self.work = self.temp / "hvo-sqlite-install.ABC123"

        bash = os.environ.get("HVO_CATALOG_TEST_BASH") or shutil.which("bash")
        self.tools.joinpath("bash").symlink_to(Path(bash).resolve(strict=True))
        self.tools.joinpath("python3").symlink_to(sys.executable)
        for utility in ("cat", "chmod", "dirname", "mkdir", "rm"):
            self.tools.joinpath(utility).symlink_to(shutil.which(utility))
        launcher = self.root / "tool"
        launcher.write_text(LAUNCHER)
        launcher.chmod(0o755)
        for utility in ("cc", "curl", "install", "ln", "make", "mv", "readlink", "realpath",
                        "sha256sum", "sqlite3", "tar", "wc", "hyg-validate"):
            self.tools.joinpath(utility).symlink_to(launcher)
        fast_tool = self.root / "fast-tool"
        fast_tool.write_text(FAST_LAUNCHER)
        fast_tool.chmod(0o755)
        for utility in ("stat", "mktemp", "jq", "sync", "nproc"):
            self.tools.joinpath(utility).symlink_to(fast_tool)
        self.env = {
            "PATH": str(self.tools),
            "HOME": str(self.root / "home"),
            # Keep the caller's TMPDIR spelling, including any symlink components.
            "TMPDIR": str(scratch / "tmp"),
            "LC_ALL": "C",
            "CDPATH": str(self.root / "decoy"),
            "PYTHONWARNINGS": "error",
            "PYTHONDONTWRITEBYTECODE": "1",
            "CATALOG_TEST_ROOT": str(self.root),
            "CATALOG_TEST_DRIVER": str(Path(__file__).resolve()),
            "CATALOG_TEST_PLATFORM": sys.platform,
            "CATALOG_TEST_STAT": shutil.which("stat"),
        }

        for script in (D3, INSTALLER, HYG):
            shutil.copy2(REPO / "scripts" / "catalog" / script, self.scripts)
        self.relocate_installer(simulated_uid=0)
        (self.scripts / HYG_BUILD).symlink_to(launcher)
        (self.scripts / "hyg-v44-common.sh").write_text(f"""\
readonly HYG44_PACKAGE_VERSION={HYG_VERSION}
hyg_fail() {{ printf 'catalog error: %s\n' "$*" >&2; return 1; }}
hyg44_validate_bundle() {{ hyg-validate "$@"; }}
""")

    def set_install_paths(self, prefix):
        self.install_root = prefix / "lib" / "hvo" / "sqlite-3.45.1"
        self.command_link = prefix / "bin" / "sqlite3"
        self.installed = self.install_root / "bin" / "sqlite3"
        self.install_staging = self.install_root.parent / ".sqlite-3.45.1.ABC123"

    def relocate_installer(self, simulated_uid):
        # Execute the production body with only the fixed destinations and UID
        # check relocated in this disposable copy. The actual script stays root-only.
        body = (REPO / "scripts" / "catalog" / INSTALLER).read_text()
        for original, substitute in (
            ("readonly INSTALL_ROOT=/usr/local/lib/hvo/sqlite-$SQLITE_VERSION",
             f"readonly INSTALL_ROOT={shlex.quote(str(self.install_root))}"),
            ("readonly COMMAND_LINK=/usr/local/bin/sqlite3",
             f"readonly COMMAND_LINK={shlex.quote(str(self.command_link))}"),
            ("[[ $EUID -eq 0 ]]", f"[[ {simulated_uid} -eq 0 ]]"),
        ):
            self.assertEqual(body.count(original), 1)
            body = body.replace(original, substitute)
        (self.scripts / INSTALLER).write_text(body)

    def remove_fixture(self):
        # A failing baseline can leave the builder's read-only bundle behind.
        for path, _, _ in os.walk(self.root):
            Path(path).chmod(0o700)
        shutil.rmtree(self.root)

    def assert_no_scratch(self):
        if self.temp.is_dir():
            self.assertEqual(list(self.temp.iterdir()), [])
        self.assertEqual(list(self.root.rglob(".d3-topology.*")), [])
        self.assertEqual(list(self.root.rglob(".sqlite-3.45.1.*")), [])

    def invoke(self, script, args, *, config=None, relative=False):
        (self.root / "calls.bin").unlink(missing_ok=True)
        config = config or {}
        (self.root / "config.json").write_text(json.dumps(config))
        env = self.env.copy()
        if "stat_owner" in config:
            path, uid = config["stat_owner"]
            env.update(CATALOG_TEST_STAT_OWNER_PATH=path, CATALOG_TEST_STAT_OWNER_UID=str(uid))
        faults = config.get("faults", {})
        if faults:
            (key, (status, stdout, stderr)), = faults.items()
            env.update(CATALOG_TEST_FAULT_TOOL=key, CATALOG_TEST_FAULT_STATUS=str(status),
                       CATALOG_TEST_FAULT_STDOUT=stdout, CATALOG_TEST_FAULT_STDERR=stderr)
        command = str(Path("catalog") / script if relative else self.scripts / script)
        return subprocess.run(
            [str(self.tools / "bash"), command, *map(str, args)], cwd=self.root, env=env,
            stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8",
            start_new_session=True, preexec_fn=reset_child_signals, timeout=15,
        )

    def expect(self, script, args, status, stdout="", stderr="", **kwargs):
        result = self.invoke(script, args, **kwargs)
        self.assertEqual((result.returncode, result.stdout, result.stderr), (status, stdout, stderr))

    def events(self):
        log = self.root / "calls.bin"
        if not log.is_file():
            return []
        fields = iter(log.read_bytes().decode().split("\0")[:-1])
        events = []
        for tool in fields:
            program, cwd, mask = (next(fields) for _ in range(3))
            env = {name: next(fields) for name in ("TMPDIR", "LC_ALL", "CDPATH")}
            argv = [next(fields) for _ in range(int(next(fields)))]
            events.append(dict(tool=tool, program=program, cwd=cwd, umask=int(mask, 8),
                               env=env, argv=argv, stdin=next(fields)))
        return events

    def calls(self, tool):
        return [event["argv"] for event in self.events() if event["tool"] == tool]

    def tools_called(self):
        return [event["tool"] for event in self.events()]

    def expect_environment(self, umask=None):
        expected = {name: self.env[name] for name in ("TMPDIR", "LC_ALL", "CDPATH")}
        self.assertEqual([event["env"] for event in self.events()], [expected] * len(self.events()))
        if umask is not None:
            self.assertEqual({event["umask"] for event in self.events()}, {umask})

    def installer_message(self, message):
        return f"sqlite installer error: {message}\n"

    def installer_error(self, args, message, **kwargs):
        self.expect(INSTALLER, args, 1, stderr=self.installer_message(message), **kwargs)

    def hyg_error(self, args, message, **kwargs):
        self.expect(HYG, args, 1, stderr=f"catalog error: {message}\n", **kwargs)


class CommandLineTests(CatalogFixture):
    def test_positional_helper_usage(self):
        for script, usage in ((D3, f"usage: {self.scripts / D3} OUTPUT_FILE\n"),
                              (HYG, f"Usage: {HYG} OUTPUT_DIRECTORY\n")):
            for args, status in ((["--help"], 0), (["-h"], 0), ([], 2), ([""], 2),
                                 (["--"], 2), (["--", ""], 2), (["--unknown"], 2),
                                 (["output", "--help"], 2), (["--help", "output"], 2),
                                 (["--", "output", "--unknown"], 2)):
                with self.subTest(script=script, args=args):
                    self.expect(script, args, status, stderr=usage)
                    self.assertEqual(self.events(), [])

    def test_installer_usage(self):
        usage = f"""\
Usage: {self.scripts / INSTALLER} (--source ARCHIVE | --fetch)

Installs the pinned SQLite 3.45.1 CLI without replacing the operating
system SQLite library. --source performs no network I/O. --fetch explicitly
downloads the checksum-pinned source archive over HTTPS.
"""
        for args, status in ((["--help"], 0), (["-h"], 0), (["--help", "EXTRA"], 2), ([], 2), (["--unknown"], 2),
                             (["--source"], 2), (["--source", ""], 2), (["--source", "--fetch"], 2),
                             (["--source", "--unknown"], 2), (["--source", "-h"], 2),
                             (["--fetch", "--source", "input"], 2), (["--source", "input", "--fetch"], 2),
                             (["--fetch", "--help"], 2), (["--source", "input", "--help"], 2),
                             (["--fetch", "--unknown"], 2), (["--fetch", "trailing"], 2),
                             (["--fetch", "--fetch"], 2)):
            with self.subTest(args=args):
                self.expect(INSTALLER, args, status, stderr=usage)
                self.assertEqual(self.events(), [])

    def test_installer_refuses_non_root_before_any_tool_runs(self):
        self.relocate_installer(simulated_uid=65534)
        self.installer_error(["--fetch"], "run as root to install beneath /usr/local")
        self.assertEqual(self.events(), [])

    def test_positional_helpers_stop_if_canonicalization_fails(self):
        for script in (D3, HYG):
            with self.subTest(script=script):
                self.expect(script, [self.output / "item"], 37, stderr="offline realpath failed\n",
                            config={"faults": {"realpath": [37, f"{self.output}\n", "offline realpath failed\n"]}})
                self.assertEqual(self.tools_called(), ["realpath"])
                self.assertEqual(list(self.output.iterdir()), [])

    def test_missing_dependencies_fail_before_io(self):
        (self.tools / "jq").unlink()
        self.expect(D3, [self.output / "chart"], 1, stderr="missing required command: jq\n")
        self.assertEqual(self.events(), [])
        (self.tools / "stat").unlink()
        self.installer_error(["--fetch"], "missing required command: stat")
        self.assertEqual(self.events(), [])


class TopologyTests(CatalogFixture):
    def test_replaces_regular_file_atomically_using_verified_recipe(self):
        output_dir = self.output / "quotes' and \\"
        output_dir.mkdir()
        alias = self.root / "aliased output"
        alias.symlink_to(output_dir, target_is_directory=True)
        output = output_dir / "-constellation\tchart.tsv"
        output.write_bytes(b"old chart\n")
        self.expect(D3, ["--", alias / output.name], 0,
                    f"Generated 88 constellations and 743 segments: {output}\n")
        self.assertEqual(output.read_bytes(), D3_FILES["generated-topology.tsv"][1])
        stage = output_dir / ".d3-topology.ABC123"
        self.assertEqual(self.tools_called(), ["realpath", "mktemp", "curl", "curl", "sha256sum",
                         "sha256sum", "jq", "jq", "sqlite3", "sqlite3", "sqlite3", "sqlite3",
                         "sha256sum", "sync", "mv", "sync"])
        self.assertEqual(self.calls("realpath"), [["-m", "--", str(alias)]])
        self.assertEqual(self.calls("mktemp"), [["-d", "--", str(output_dir / ".d3-topology.XXXXXX")]])
        self.assertEqual(self.calls("curl"), [
            ["--disable", "--fail", "--location", "--proto", "=https", "--tlsv1.2",
             f"{D3_URL}/{name}", "--output", name] for name in tuple(D3_FILES)[:2]
        ])
        hashes = [event for event in self.events() if event["tool"] == "sha256sum"]
        self.assertEqual([(event["argv"], event["stdin"]) for event in hashes],
                         [(["--check", "--status"], f"{digest}  {name}\n")
                          for name, (digest, _) in D3_FILES.items()])
        self.assertEqual(self.calls("jq"), [
            ["-r", ".features[] | [.geometry.coordinates[0], .geometry.coordinates[1], .id] | @tsv", "stars.14.json"],
            ["-r", """
  .features[] as $feature |
  $feature.geometry.coordinates[] |
  . as $line |
  range(0; length - 1) as $index |
  [($feature.id | ascii_upcase), $line[$index][0], $line[$index][1],
   $line[$index + 1][0], $line[$index + 1][1]] |
  @tsv
""", "constellations.lines.json"],
        ])
        sql_args = ["-batch", "-init", "/dev/null", "topology.sqlite"]
        self.assertEqual(self.calls("sqlite3"), [sql_args] + [sql_args + [query] for query in D3_QUERIES])
        query_script = next(event["stdin"] for event in self.events() if event["tool"] == "sqlite3")
        self.assertEqual([line for line in query_script.splitlines() if line.startswith((".import ", ".output "))],
                         [".import stars.tsv stars", ".import segments.tsv segments",
                          ".output generated-topology.tsv", ".output stdout"])
        self.assertEqual({event["cwd"] for event in self.events()[2:]}, {str(stage)})
        self.assertEqual(self.calls("sync"), [["-f", "--", "generated-topology.tsv"], ["-f", "--", str(output_dir)]])
        self.assertEqual(self.calls("mv"), [["-Tf", "--", "generated-topology.tsv", str(output)]])
        self.expect_environment()
        self.assertEqual(list(output_dir.iterdir()), [output])

    def test_dash_prefixed_relative_output(self):
        output = self.root / "-chart.tsv"
        self.expect(D3, ["--", output.name], 0, f"Generated 88 constellations and 743 segments: {output}\n")
        self.assertEqual(output.read_bytes(), D3_FILES["generated-topology.tsv"][1])
        self.assertEqual(self.calls("realpath"), [["-m", "--", "."]])

    def test_canonical_output_parent_ending_in_newline_is_preserved(self):
        parent = self.output / "newline\n"
        parent.mkdir()
        output = parent / "chart.tsv"
        self.expect(D3, [output], 0, f"Generated 88 constellations and 743 segments: {output}\n")
        self.assertEqual(output.read_bytes(), D3_FILES["generated-topology.tsv"][1])
        self.assertEqual(self.calls("mktemp"), [["-d", "--", str(parent / ".d3-topology.XXXXXX")]])
        self.assertEqual(list(parent.iterdir()), [output])

    def test_unsafe_destinations_are_refused_before_fetching(self):
        existing = self.output / "existing.tsv"
        existing.write_bytes(b"keep me\n")
        dangling = self.output / "missing.tsv"
        directory = self.output / "directory"
        directory.mkdir()
        fifo = self.output / "fifo"
        os.mkfifo(fifo)
        for index, dest in enumerate((existing, dangling, directory)):
            link = self.output / f"link {index}"
            link.symlink_to(dest)
            for path in (link, self.output / "nonexistent" / ".." / link.name):
                with self.subTest(path=path):
                    self.expect(D3, [path], 1, stderr=f"output is not a regular nonsymlink file: {link}\n")
                    self.assertEqual(self.tools_called(), ["realpath"])
                    self.assertEqual(link.readlink(), dest)
        self.assertEqual(existing.read_bytes(), b"keep me\n")
        self.assertFalse(dangling.exists())

        for path in (str(directory), str(fifo)):
            with self.subTest(path=path):
                self.expect(D3, [path], 1, stderr=f"output is not a regular nonsymlink file: {path}\n")
                self.assertEqual(self.tools_called(), ["realpath"])
        self.expect(D3, [f"{existing}/"], 1, stderr=f"output parent is missing or unsafe: {existing}\n")
        self.assertEqual(self.tools_called(), ["realpath"])
        self.assertEqual(existing.read_bytes(), b"keep me\n")
        for parent in (self.output / "absent", existing):
            self.expect(D3, [parent / "chart.tsv"], 1, stderr=f"output parent is missing or unsafe: {parent}\n")
            self.assertEqual(self.tools_called(), ["realpath"])

    def test_fetch_checksum_and_write_failures_keep_the_existing_output(self):
        output = self.output / "chart.tsv"
        output.write_bytes(b"old chart\n")
        cases = [
            ("curl:constellations.lines.json", 28, "offline transfer failed\n", False),
            *[(f"sha256sum:{name}", 1, "", False) for name in D3_FILES],
            ("sqlite3:generate", 37, "offline query failed\n", False),
            ("sync:file", 37, "offline file sync failed\n", False),
            ("mv", 37, "offline rename failed\n", False),
            ("sync:directory", 37, "offline directory sync failed\n", True),
        ]
        for tool, status, error, published in cases:
            with self.subTest(tool=tool):
                self.expect(D3, [output], status, stderr=error, config={"faults": {tool: [status, "", error]}})
                self.assertEqual(output.read_bytes(), D3_FILES["generated-topology.tsv"][1] if published else b"old chart\n")
                self.assertEqual(bool(self.calls("mv")), tool in ("mv", "sync:directory"))
                self.assertEqual(list(self.output.iterdir()), [output])

    def test_counts_are_exact_strings_and_all_must_match(self):
        output = self.output / "chart.tsv"
        for query, value, display in zip(D3_QUERIES, ("743+0", "742", "089"), (
            "88 constellations, 743+0 segments, 743 resolved",
            "88 constellations, 743 segments, 742 resolved",
            "089 constellations, 743 segments, 743 resolved",
        )):
            with self.subTest(query=query):
                self.expect(D3, [output], 1, stderr=f"unexpected topology counts: {display}\n",
                            config={"counts": {query: value}})
                self.assertEqual(len(self.calls("sha256sum")), 2)
                self.assertEqual(self.calls("sync"), [])
                self.assertEqual(list(self.output.iterdir()), [])

    def test_signals_remove_topology_staging(self):
        for sig in CLEANUP_SIGNALS:
            with self.subTest(sig=sig):
                parent = self.output / sig.name
                parent.mkdir()
                self.expect(D3, [parent / "chart.tsv"], 128 + sig,
                            config={"signal_tool": "curl:constellations.lines.json", "signal": sig})
                self.assertEqual(len(self.calls("curl")), 1)
                self.assertEqual(list(parent.iterdir()), [])


class InstallerTests(CatalogFixture):
    def verify_install(self):
        self.assertEqual(self.installed.read_text(), LAUNCHER)
        self.assertEqual(stat.S_IMODE(self.installed.stat().st_mode), 0o755)
        identity = self.install_root / "source.sha256"
        self.assertEqual(identity.read_text(), SQLITE_IDENTITY)
        self.assertEqual(stat.S_IMODE(identity.stat().st_mode), 0o644)
        self.assertEqual(self.command_link.readlink(), self.installed)
        self.assertEqual(self.calls("readlink"), [["-f", "--", str(self.command_link)]])
        self.assert_no_scratch()

    def test_source_is_offline_and_paths_with_spaces_stay_single_arguments(self):
        self.set_install_paths(self.root / "local prefix's path")
        self.relocate_installer(simulated_uid=0)
        (self.tools / "curl").unlink()
        self.temp = self.root / "temp space's path"
        self.temp.mkdir()
        self.work = self.temp / "hvo-sqlite-install.ABC123"
        (self.root / "relative temp alias").symlink_to(self.temp)
        self.env["TMPDIR"] = "relative temp alias"
        archive = self.root / "-local archive.tar.gz"
        write_archive(archive)
        self.expect(INSTALLER, ["--source", archive.name], 0,
                    f"SQLite 3.45.1 CLI installed at {self.installed}.\n", config={"padded_wc": True})
        self.verify_install()
        staged_archive = self.work / SQLITE_ARCHIVE
        self.assertEqual(self.calls("curl"), [])
        self.assertEqual(self.calls("realpath"), [["-e", "--", "relative temp alias"]])
        self.assertEqual(self.calls("install"), [
            ["-m", "0600", "--", archive.name, str(staged_archive)],
            ["-m", "0755", "--", str(self.work / "source" / "sqlite3"),
             str(self.install_staging / "bin" / "sqlite3")],
        ])
        self.assertEqual(self.calls("mktemp"), [["-d", "--", str(path.with_suffix(".XXXXXX"))]
                         for path in (self.work, self.install_staging)])
        self.assertEqual(self.calls("wc"), [["-c"]])
        self.assertEqual(self.calls("sha256sum"), [[]])
        self.assertEqual(self.calls("tar"), [["-xzf", str(staged_archive), "-C", str(self.work / "source"),
                                             "--strip-components=1"]])
        self.assertEqual(self.calls("configure"), [[f"--prefix={self.work / 'prefix'}", "--disable-shared",
                         "--enable-static", "--enable-static-shell", "--disable-readline",
                         "--disable-editline", "--disable-dynamic-extensions", "CFLAGS=-O2"]])
        self.assertEqual(self.calls("nproc"), [[]])
        self.assertEqual(self.calls("make"), [["-j3", "sqlite3"]])
        self.assertEqual(self.calls("mv"), [["-Tn", "--", str(self.install_staging), str(self.install_root)]])
        self.assertEqual(self.calls("ln"), [["-sT", "--", str(self.installed), str(self.command_link)]])
        self.assertEqual(self.calls("sqlite3"), [["--version"],
                         ["-batch", "-init", "/dev/null", ":memory:", JSON_PROBE], ["--version"]])
        programs = [event["program"] for event in self.events() if event["tool"] == "sqlite3"]
        self.assertEqual(programs, [str(self.work / "source" / "sqlite3")] * 2 + [str(self.command_link)])
        self.expect_environment(0o022)

    def test_fetch_arguments_and_explicit_double_dash_local_name(self):
        self.expect(INSTALLER, ["--fetch"], 0, f"SQLite 3.45.1 CLI installed at {self.installed}.\n")
        self.verify_install()
        self.assertEqual(self.calls("curl"), [[
            "--disable", "--fail", "--location", "--proto", "=https", "--tlsv1.2",
            "--connect-timeout", "30", "--max-time", "180", "--max-redirs", "5",
            "--max-filesize", str(SQLITE_LENGTH), SQLITE_URL, "--output", str(self.work / SQLITE_ARCHIVE),
        ]])
        sqlite_id = self.installed.stat().st_ino
        write_archive(self.root / "--fetch")
        self.expect(INSTALLER, ["--source", "./--fetch"], 0, f"SQLite 3.45.1 CLI installed at {self.installed}.\n")
        self.verify_install()
        self.assertEqual(self.installed.stat().st_ino, sqlite_id)
        self.assertEqual(self.calls("curl"), [])
        self.assertEqual(self.calls("install"), [["-m", "0600", "--", "./--fetch", str(self.work / SQLITE_ARCHIVE)]])
        self.assertEqual(self.calls("sha256sum"), [[], [], []])
        self.assertEqual(self.calls("mv"), [])
        self.assertEqual(self.calls("ln"), [["-sfnT", "--", str(self.installed), str(self.command_link)]])

    def test_source_symlink_directory_and_missing_file_are_refused(self):
        write_archive(self.archive)
        source_link = self.root / "linked archive"
        source_link.symlink_to(self.archive)
        for source in (source_link, self.output, self.root / "missing"):
            with self.subTest(source=source):
                self.installer_error(["--source", source], f"source is not a regular nonsymlink file: {source}")
                self.assertEqual(self.events(), [])

    def test_non_directory_tmpdir_is_refused(self):
        self.archive.touch()
        self.env["TMPDIR"] = str(self.archive)
        self.installer_error(["--fetch"], f"temporary directory is missing or unsafe: {self.archive}")
        self.assertEqual(self.tools_called(), ["realpath"])

    def test_tmpdir_ending_in_newline_is_preserved(self):
        self.temp = self.root / "tmp\n"
        self.temp.mkdir()
        self.env["TMPDIR"] = str(self.temp)
        self.expect(INSTALLER, ["--fetch"], 0, f"SQLite 3.45.1 CLI installed at {self.installed}.\n")
        self.verify_install()
        self.assertEqual(self.calls("realpath"), [["-e", "--", str(self.temp)]])
        self.assertEqual(self.calls("mktemp")[0], ["-d", "--", str(self.temp / "hvo-sqlite-install.XXXXXX")])

    def test_fetch_requires_curl(self):
        (self.tools / "curl").unlink()
        self.installer_error(["--fetch"], "missing required command: curl")
        self.assertEqual(self.events(), [])

    def test_checks_archive_type_length_and_digest_before_extracting(self):
        cases = (
            (["--fetch"], {"archive_symlink": True}, "source archive is not a regular nonsymlink file"),
            (["--fetch"], {"length": SQLITE_LENGTH - 1}, "source archive length mismatch"),
            (["--source", self.archive], {}, "source archive SHA-256 mismatch"),
        )
        write_archive(self.archive, b"wrong data\n")
        for args, config, message in cases:
            with self.subTest(message=message):
                self.installer_error(args, message, config=config)
                self.assertEqual(self.calls("tar"), [])
                self.assertEqual(self.calls("make"), [])
                self.assertFalse(self.install_root.exists())
                self.assert_no_scratch()

    def test_external_failure_status_is_preserved_even_with_success_shaped_output(self):
        errors = [
            ("realpath", "", "offline realpath failed\n"),
            ("mktemp", "", "offline mktemp failed\n"),
            (f"curl:{SQLITE_ARCHIVE}", "", "offline download failed\n"),
            ("wc", f"{SQLITE_LENGTH}\n", "offline length read failed\n"),
            ("sha256sum", f"{SQLITE_SHA}  -\n", "offline digest read failed\n"),
            ("tar", "", "offline extract failed\n"),
            ("configure", "", "offline configure failed\n"),
            ("nproc", "3\n", "offline job probe failed\n"),
            ("make", "", "offline make failed\n"),
            ("sqlite3:built-version", SQLITE_VERSION, "offline version probe failed\n"),
            ("sqlite3:built-json", "1\n", "offline JSON probe failed\n"),
        ]
        for tool, stdout, stderr in errors:
            with self.subTest(tool=tool):
                self.expect(INSTALLER, ["--fetch"], 37, stderr=stderr,
                            config={"faults": {tool: [37, stdout, stderr]}})
                self.assertFalse(self.install_root.exists())
                self.assert_no_scratch()

    def test_bad_build_probes_and_symlink_executable_prevent_installation(self):
        cases = [
            ({"faults": {"nproc": [0, "0\n", ""]}}, "nproc did not report a positive job count"),
            ({"built_symlink": True}, "build did not produce sqlite3"),
            ({"faults": {"sqlite3:built-version": [0, "9.99.9 fixture\n", ""]}}, "built CLI version mismatch"),
            ({"faults": {"sqlite3:built-json": [0, "0\n", ""]}}, "built CLI lacks required JSON support"),
        ]
        for config, message in cases:
            with self.subTest(message=message):
                self.installer_error(["--fetch"], message, config=config)
                self.assertFalse(self.install_root.exists())
                self.assertEqual(self.calls("ln"), [])
                self.assert_no_scratch()

    def create_existing_install(self):
        self.installed.parent.mkdir(parents=True, exist_ok=True)
        self.installed.write_text(LAUNCHER)
        self.installed.chmod(0o755)
        (self.install_root / "source.sha256").write_text(SQLITE_IDENTITY)

    def test_existing_cli_is_authenticated_before_execution(self):
        self.create_existing_install()
        cases = [
            (LAUNCHER, 0o755, SQLITE_IDENTITY, {"stat_owner": [str(self.installed), 65534]},
             "existing SQLite CLI is not owned by root"),
            (LAUNCHER, 0o775, SQLITE_IDENTITY, {}, "existing SQLite CLI is group- or world-writable"),
            (LAUNCHER + "# different executable\n", 0o755, SQLITE_IDENTITY, {},
             "existing SQLite CLI differs from the checksum-verified source build"),
            (LAUNCHER, 0o755, SQLITE_IDENTITY, {"faults": {"sha256sum:cli": [0, "", ""]}},
             "existing SQLite CLI differs from the checksum-verified source build"),
            (LAUNCHER, 0o755, "different source\n", {}, "existing install has the wrong source identity"),
        ]
        for body, mode, source_identity, config, message in cases:
            with self.subTest(message=message):
                self.installed.write_text(body)
                self.installed.chmod(mode)
                (self.install_root / "source.sha256").write_text(source_identity)
                self.installer_error(["--fetch"], message, config=config)
                self.assertEqual([event["program"] for event in self.events() if event["tool"] == "sqlite3"],
                                 [str(self.work / "source" / "sqlite3")] * 2)
                self.assertFalse(self.command_link.is_symlink())
                self.assertEqual(self.installed.read_text(), body)
                self.assert_no_scratch()

    def test_failed_json_probe_for_an_authenticated_install_stops_linking(self):
        self.create_existing_install()
        self.expect(INSTALLER, ["--fetch"], 37, stderr="offline installed JSON probe failed\n",
                    config={"faults": {"sqlite3:installed-json": [37, "1\n", "offline installed JSON probe failed\n"]}})
        self.assertEqual(self.calls("ln"), [])
        self.assertFalse(self.command_link.is_symlink())
        self.assert_no_scratch()

    def test_rejects_populated_symlink_install_root(self):
        self.create_existing_install()
        target = self.output / "existing install"
        self.install_root.rename(target)
        self.install_root.symlink_to(target, target_is_directory=True)
        self.installer_error(["--fetch"], f"existing install root is not a valid physical installation: {self.install_root}")
        self.assertEqual(self.install_root.readlink(), target)
        self.assertEqual((target / "bin" / "sqlite3").read_text(), LAUNCHER)
        self.assertEqual((target / "source.sha256").read_text(), SQLITE_IDENTITY)
        self.assertEqual(self.calls("ln"), [])

    def test_rejects_symlinked_install_and_command_parents(self):
        for parent in (self.install_root.parent, self.command_link.parent):
            with self.subTest(parent=parent):
                parent.parent.mkdir(parents=True, exist_ok=True)
                parent.symlink_to(self.output, target_is_directory=True)
                try:
                    self.installer_error(["--fetch"], f"install directory is not a physical directory: {parent}")
                    self.assertEqual(parent.readlink(), self.output)
                    self.assertEqual(list(self.output.iterdir()), [])
                    self.assertFalse(self.install_root.exists())
                    self.assertEqual(self.calls("ln"), [])
                finally:
                    parent.unlink()

    def test_rejects_unowned_or_writable_install_directories(self):
        self.create_existing_install()
        install_parent = self.install_root.parent
        command_parent = self.command_link.parent
        command_parent.mkdir()
        for directory, mode, config in (
            (install_parent, 0o755, {"stat_owner": [str(install_parent), 65534]}),
            (install_parent, 0o775, {}),
            (install_parent.parent, 0o757, {}),
            (command_parent, 0o775, {}),
            (command_parent, 0o757, {}),
            (self.install_root, 0o775, {}),
            (self.installed.parent, 0o757, {}),
        ):
            with self.subTest(directory=directory, mode=oct(mode)):
                directory.chmod(mode)
                try:
                    self.installer_error(["--fetch"], "install directory is not root-owned or is group- or world-writable: "
                                         f"{directory}", config=config)
                    self.assertEqual(self.calls("ln"), [])
                finally:
                    directory.chmod(0o755)

    def test_preexisting_command_is_preserved_and_symlinks_are_replaced(self):
        self.command_link.parent.mkdir(parents=True)
        self.command_link.write_text("existing command\n")
        self.installer_error(["--fetch"], f"refusing to replace non-symlink command: {self.command_link}")
        self.assertEqual(self.events(), [])
        self.assertEqual(self.command_link.read_text(), "existing command\n")
        self.assertFalse(self.install_root.exists())
        self.command_link.unlink()

        for target in (self.output, self.root / "missing target"):
            with self.subTest(target=target):
                self.command_link.symlink_to(target)
                self.expect(INSTALLER, ["--fetch"], 0, f"SQLite 3.45.1 CLI installed at {self.installed}.\n")
                self.verify_install()
                self.assertEqual(self.calls("ln"), [["-sfnT", "--", str(self.installed), str(self.command_link)]])
                self.assertEqual(list(self.output.iterdir()), [])
                self.command_link.unlink()

    def test_late_install_root_is_not_replaced_or_used_as_a_directory(self):
        self.installer_error(["--fetch"], f"install root appeared during installation: {self.install_root}",
                             config={"late_install_root": True})
        self.assertEqual(list(self.install_root.iterdir()), [])
        self.assertEqual(self.calls("ln"), [])
        self.assert_no_scratch()

    def test_link_failure_leaves_verified_install_for_retry(self):
        self.expect(INSTALLER, ["--fetch"], 37, stderr="offline link failed\n",
                    config={"faults": {"ln": [37, "", "offline link failed\n"]}})
        self.assertEqual(self.installed.read_text(), LAUNCHER)
        self.assertFalse(self.command_link.is_symlink())
        self.assert_no_scratch()
        self.expect(INSTALLER, ["--fetch"], 0, f"SQLite 3.45.1 CLI installed at {self.installed}.\n")
        self.verify_install()
        self.assertEqual(self.calls("mv"), [])

    def test_detects_bad_link_target_and_wrong_linked_cli_version(self):
        self.create_existing_install()
        for key, stdout, message in (
            ("readlink", f"{self.output / 'wrong'}\n", "command link verification failed"),
            ("sqlite3:linked-version", "9.99.9 fixture\n", "installed CLI version verification failed"),
        ):
            with self.subTest(key=key):
                self.installer_error(["--fetch"], message, config={"faults": {key: [0, stdout, ""]}})
                self.assert_no_scratch()

    def test_link_verification_preserves_failure_status_with_success_shaped_output(self):
        self.create_existing_install()
        for tool, stdout in (("readlink", f"{self.installed}\n"), ("sqlite3:linked-version", SQLITE_VERSION)):
            with self.subTest(tool=tool):
                stderr = f"offline {tool} failed\n"
                self.expect(INSTALLER, ["--fetch"], 37, stderr=stderr,
                            config={"faults": {tool: [37, stdout, stderr]}})
                self.verify_install()

    def test_signals_remove_installer_work(self):
        fixture_dir = Path(self.env["TMPDIR"]).parent
        for sig in CLEANUP_SIGNALS:
            with self.subTest(sig=sig):
                root = self.root / sig.name
                temp = root / "tmp"
                temp.mkdir(parents=True)
                self.env["TMPDIR"] = str(fixture_dir / sig.name / "tmp")
                self.set_install_paths(root / "local")
                self.relocate_installer(simulated_uid=0)
                self.expect(INSTALLER, ["--fetch"], 128 + sig, config={"signal_tool": "make", "signal": sig})
                self.assertEqual(self.calls("make"), [["-j3", "sqlite3"]])
                self.assertFalse(self.install_root.exists())
                self.assertEqual(list(temp.iterdir()), [])


class PrepareContractsTests(CatalogFixture):
    def test_relative_entrypoint_uses_physical_script_dir_and_keeps_output_protocol(self):
        output = self.root / "bundle space"
        bundle = output / "build" / f"{HYG_VERSION}.bundle"
        self.expect(HYG, [output.name], 0, f"HVO_PRODUCTION_CATALOG_BUNDLE={bundle}\n",
                    HYG_BUILD_LOG, relative=True)
        self.assertEqual(stat.S_IMODE(output.stat().st_mode), 0o700)
        self.assertEqual(self.tools_called(), ["realpath", HYG_BUILD, "hyg-validate"])
        self.assertEqual(self.calls("realpath"), [["-m", "--", "."]])
        self.assertEqual(self.calls(HYG_BUILD), [["--fetch", str(output / "build")]])
        self.assertEqual(self.calls("hyg-validate"), [[str(bundle)]])
        self.assertEqual((output / "build" / "hyg_v44.csv.gz").read_bytes(), b"retained source fixture\n")
        self.assertEqual([event["program"] for event in self.events() if event["tool"] == HYG_BUILD],
                         [str(self.scripts / HYG_BUILD)])
        self.expect_environment(0o077)

    def test_dash_prefixed_relative_directory(self):
        output = self.root / "-contracts"
        bundle = output / "build" / f"{HYG_VERSION}.bundle"
        self.expect(HYG, ["--", output.name], 0, f"HVO_PRODUCTION_CATALOG_BUNDLE={bundle}\n", HYG_BUILD_LOG)
        self.assertEqual(self.calls(HYG_BUILD), [["--fetch", str(output / "build")]])

    def test_gnu_canonical_parent_and_directory_slash(self):
        alias = self.root / "output alias"
        alias.symlink_to(self.output, target_is_directory=True)
        output = self.output / "contracts"
        bundle = output / "build" / f"{HYG_VERSION}.bundle"
        self.expect(HYG, [f"{alias}/missing/../contracts///"], 0, f"HVO_PRODUCTION_CATALOG_BUNDLE={bundle}\n",
                    HYG_BUILD_LOG)
        self.assertEqual(self.calls("realpath"), [["-m", "--", f"{alias}/missing/.."]])
        self.assertEqual(self.calls(HYG_BUILD), [["--fetch", str(output / "build")]])

    def test_existing_root_and_symlink_outputs_are_untouched(self):
        file = self.output / "existing"
        file.write_text("keep\n")
        dangling = self.output / "missing"
        link = self.output / "dangling link"
        link.symlink_to(dangling)
        directory_link = self.root / "directory link"
        directory_link.symlink_to(self.output, target_is_directory=True)
        for path in ("/", ".", self.output, file, f"{link}///", f"{directory_link}/",
                     self.output / "nonexistent" / ".." / link.name):
            with self.subTest(path=path):
                self.hyg_error([path], "contract bundle output must not already exist")
                self.assertEqual(self.tools_called(), ["realpath"])
        self.hyg_error([self.output / "absent" / "bundle"],
                       f"contract bundle output parent is not a safe directory: {self.output / 'absent'}")
        self.assertEqual(self.tools_called(), ["realpath"])
        self.assertEqual(file.read_text(), "keep\n")
        self.assertEqual(link.readlink(), dangling)
        self.assertFalse(dangling.exists())

    def test_newline_in_canonical_output_would_break_assignment(self):
        parent = self.output / "newline\n"
        parent.mkdir()
        alias = self.root / "alias"
        alias.symlink_to(parent)
        self.hyg_error([alias / "bundle"], "contract bundle output path must not contain a newline")
        self.assertEqual(self.tools_called(), ["realpath"])
        self.assertEqual(list(parent.iterdir()), [])

    def test_builder_and_validator_failures_clean_up_and_allow_retry(self):
        output = self.output / "contracts"
        bundle = output / "build" / f"{HYG_VERSION}.bundle"
        self.expect(HYG, [output], 37, stderr="builder diagnostic\n",
                    config={"faults": {HYG_BUILD: [37, "builder diagnostic\n", ""]}})
        self.assertEqual(self.calls("hyg-validate"), [])
        self.assertFalse(output.exists())
        self.expect(HYG, [output], 1, stderr=HYG_BUILD_LOG + "catalog error: invalid bundle\n",
                    config={"faults": {"hyg-validate": [1, "", "catalog error: invalid bundle\n"]}})
        self.assertEqual(self.calls("hyg-validate"), [[str(bundle)]])
        self.assertFalse(output.exists())
        self.expect(HYG, [output], 0, f"HVO_PRODUCTION_CATALOG_BUNDLE={bundle}\n", HYG_BUILD_LOG)

    def test_signals_remove_partial_contracts(self):
        for sig in CLEANUP_SIGNALS:
            with self.subTest(sig=sig):
                output = self.output / f"contracts-{sig.name}"
                self.expect(HYG, [output], 128 + sig, stderr=HYG_BUILD_LOG,
                            config={"signal_tool": HYG_BUILD, "signal": sig})
                self.assertEqual(self.calls("hyg-validate"), [])
                self.assertFalse(output.exists())


if __name__ == "__main__":
    unittest.main()
