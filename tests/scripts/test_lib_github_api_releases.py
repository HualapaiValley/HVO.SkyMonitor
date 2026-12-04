"""Offline contracts for the GitHub reads and version decisions used by release gates."""

import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import tempfile
import time
import unittest


ROOT = Path(__file__).absolute().parents[2]
SIGNALS = (signal.SIGHUP, signal.SIGINT, signal.SIGTERM)
ENDPOINT = "repos/example/project/releases"
SHAPE = 'type == "object"'
SOURCE = '''set -euo pipefail
source "$LIB/github-api.sh"
source "$LIB/releases.sh"
'''


def reset_signals():
    for sig in SIGNALS:
        signal.signal(sig, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, SIGNALS)


def metadata(path):
    stat = path.lstat()
    return (stat.st_dev, stat.st_ino, stat.st_mode, stat.st_nlink, stat.st_uid,
            stat.st_gid, stat.st_size, stat.st_mtime_ns, stat.st_ctime_ns)


def http(body, status=200, newline="\r\n", version="2.0"):
    return newline.join((f"HTTP/{version} {status} Response", "Content-Type: application/json", "", body))


def release(tag, draft=False, prerelease=False):
    return {"tag_name": tag, "draft": draft, "prerelease": prerelease}


# One file per response and one NUL-delimited argv record per call. An unscripted
# request is an error even if a caller would otherwise accept its exit status.
GH = r'''n=0
if [ -f "$FIXTURE/count" ]; then IFS= read -r n < "$FIXTURE/count"; fi
n=$((n + 1))
printf '%s\n' "$n" > "$FIXTURE/count"
printf '%s\0' "$@" > "$FIXTURE/call.$n"
if [ ! -f "$FIXTURE/$n.http" ]; then
    echo "unscripted gh call $n" >> "$UNEXPECTED"
    exit 90
fi
if IFS= read -r input; then
    echo 'gh inherited caller input' >> "$UNEXPECTED"
    exit 93
fi
if [ -f "$FIXTURE/$n.signal" ]; then
    IFS= read -r sig < "$FIXTURE/$n.signal"
    kill -s "$sig" 0
fi
cat "$FIXTURE/$n.http"
if [ -f "$FIXTURE/$n.err" ]; then cat "$FIXTURE/$n.err" >&2; fi
rc=0
if [ -f "$FIXTURE/$n.rc" ]; then IFS= read -r rc < "$FIXTURE/$n.rc"; fi
exit "$rc"
'''


class SystemBash(unittest.TestCase):
    bash = "/bin/bash"

    def setUp(self):
        # Preserve the supplied TMPDIR spelling, including any symlink components.
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory(dir=os.environ.get("TMPDIR"))))
        self.bin = self.root / "bin"
        self.tmp = self.root / "temp space"
        self.fixture = self.root / "responses"
        for directory in (self.bin, self.tmp, self.fixture):
            directory.mkdir(mode=0o700)
        self.env = {
            "PATH": str(self.bin), "HOME": str(self.root), "LC_ALL": "C",
            "TMPDIR": str(self.tmp), "LIB": str(ROOT / "scripts/lib"),
            "FIXTURE": str(self.fixture), "UNEXPECTED": str(self.root / "unexpected"),
        }
        # A closed PATH exercises the real parser and local utilities but has no
        # route to a logged-in CLI, a user's Git configuration, or a network client.
        for tool in ("cat", "cut", "dirname", "env", "jq", "mktemp", "rm", "sed", "tr"):
            executable = shutil.which(tool)
            self.assertIsNotNone(executable, f"{tool} is required for the release scripts")
            (self.bin / tool).symlink_to(executable)
            self.env["REAL_" + tool.upper()] = executable
        self.stub("gh", GH)
        for tool in ("git", "curl", "wget", "ssh", "docker", "skopeo"):
            self.stub(tool, 'echo "$0" >> "$UNEXPECTED"\nexit 92\n')

    def stub(self, name, script):
        tool = self.bin / name
        tool.unlink(missing_ok=True)
        tool.write_text("#!/bin/sh\nset -eu\n" + script, encoding="utf-8")
        tool.chmod(0o700)

    def responses(self, *answers):
        shutil.rmtree(self.fixture)
        self.fixture.mkdir(mode=0o700)
        for n, answer in enumerate(answers, 1):
            body, rc, error = (answer, 0, "") if isinstance(answer, str) else answer
            (self.fixture / f"{n}.http").write_bytes(body.encode("utf-8"))
            if rc:
                (self.fixture / f"{n}.rc").write_text(f"{rc}\n", encoding="utf-8")
            if error:
                (self.fixture / f"{n}.err").write_bytes(error.encode("utf-8"))

    def calls(self):
        count = self.fixture / "count"
        total = int(count.read_text()) if count.exists() else 0
        return [(self.fixture / f"call.{i}").read_bytes().decode().split("\0")[:-1]
                for i in range(1, total + 1)]

    def invoke(self, argv, *, env=None, cwd=None):
        before = set(self.tmp.iterdir())
        with subprocess.Popen(
            argv, env=self.env | (env or {}), cwd=cwd or self.root,
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            encoding="utf-8", start_new_session=True, preexec_fn=reset_signals,
        ) as process:
            try:
                out, err = process.communicate(timeout=60)
            finally:
                # Check the whole private process group, including children that
                # closed their pipes. Reap a timed-out or leaking fixture on failure.
                deadline = time.monotonic() + 1
                while True:
                    try:
                        os.killpg(process.pid, 0)
                    except ProcessLookupError:
                        break
                    if time.monotonic() >= deadline:
                        os.killpg(process.pid, signal.SIGKILL)
                        process.communicate(timeout=5)
                        self.fail(f"process group {process.pid} survived the command")
                    time.sleep(0.01)
        unexpected = self.root / "unexpected"
        if unexpected.exists():
            self.fail(unexpected.read_text())
        self.assertEqual(set(self.tmp.iterdir()), before, "temporary files left by the library")
        return process.returncode, out, err

    def shell(self, *args, script='"$@"', env=None):
        return self.invoke([self.bash, "--noprofile", "--norc", "-c", SOURCE + script,
                            "caller", *args], env=env)

    def test_read_preserves_wire_body_and_gh_arguments(self):
        body = ' {\r\n  "message": "café"\r\n}\n\n'
        extra = ["--method", "GET", "-f", "branch=release candidate", "-f", "q=*"]
        for newline, version in (("\r\n", "1.1"), ("\n", "2"), ("\r\n", "2.0")):
            with self.subTest(newline=newline, version=version):
                self.responses(http(body, newline=newline, version=version))
                self.assertEqual(self.shell("github_api_read", "the run", SHAPE, ENDPOINT,
                                            *extra, script='IFS=:; "$@" > "$FIXTURE/output" <<< "caller input"'),
                                 (0, "", ""))
                self.assertEqual((self.fixture / "output").read_bytes(), body.encode())
                self.assertEqual(self.calls(), [["api", "--include", ENDPOINT, *extra]])
        self.responses("HTTP/2 200\n\nfalse")
        self.assertEqual(self.shell("github_api_read", "flag", 'type == "boolean"', ENDPOINT),
                         (0, "false", ""))

    def test_uncertain_reads_produce_only_the_named_diagnostic(self):
        for wire, rc, reason in (
            ("", 1, "no answer from GitHub"),
            ("junk\r\n\r\n{}", 0, "no answer from GitHub"),
            ("HTTP/ 200 OK\n\n{}", 0, "no answer from GitHub"),
            ("HTTP/1..1 200 OK\n\n{}", 0, "no answer from GitHub"),
            ("HTTP/2 2000 OK\n\n{}", 0, "no answer from GitHub"),
            (http("{}", 201), 0, "201"),
            (http("{}", 503), 1, "503"),
            (http("{}"), 9, "200, but gh failed"),
            ("HTTP/2 200 OK\nContent-Type: application/json\n{}", 0, "200, but not one JSON document"),
            (http(""), 0, "200, but not one JSON document"),
            (http(" {}\n {}"), 0, "200, but not one JSON document"),
            (http("{} trailing"), 0, "200, but not one JSON document"),
            (http("[]"), 0, "200, but not the expected answer"),
        ):
            with self.subTest(wire=wire, rc=rc):
                self.responses((wire, rc, "gh:  bad\r\n\n" + "x" * 310 + "\r\n"))
                detail = ("gh: bad " + "x" * 310)[:300]
                self.assertEqual(self.shell("github_api_read", "the tag", SHAPE, ENDPOINT),
                                 (1, "", f"::error::cannot read the tag ({reason}): {detail}\n"))

    def test_only_github_404_can_mean_absent(self):
        valid = '{"message":"Not Found","documentation_url":"docs"}'
        for body, rc, optional, absent in (
            (valid, 1, True, True), (valid, 1, False, False), (valid, 0, True, False),
            ("{}", 1, True, False), ('{"message":404}', 1, True, False),
            (valid + valid, 1, True, False), ("<html>missing</html>", 1, True, False),
        ):
            with self.subTest(body=body, rc=rc, optional=optional):
                self.responses((http(body, 404), rc, "gh: missing\n"))
                flag = ["--absent-ok"] if optional else []
                result = self.shell("github_api_read", *flag, "the tag", SHAPE, ENDPOINT,
                                    script='[[ $GITHUB_API_ABSENT == 3 ]]; "$@"')
                self.assertEqual(result, (3, "", "") if absent else
                                 (1, "", "::error::cannot read the tag (404): gh: missing\n"))

    def test_shape_is_a_jq_filter_and_never_a_cli_option(self):
        for shape, accepted in (('type == "object" # expected', True), ("-1", True),
                                ("--help", False), ("empty", False), ("broken(", False)):
            with self.subTest(shape=shape):
                self.responses(http("{}"))
                result = self.shell("github_api_read", "tag", shape, ENDPOINT)
                self.assertEqual(result, (0, "{}", "") if accepted else
                                 (1, "", "::error::cannot read tag (200, but not the expected answer)\n"))

    def test_usage_and_invalid_endpoints_do_not_call_gh(self):
        for name, usage, args in (
            ("github_api_read", "[--absent-ok] <what> <shape> <path> [gh api arguments...]",
             [[], ["--absent-ok", "label", SHAPE], ["label", SHAPE, "--help"], ["label", SHAPE, ""]]),
            ("github_api_read_list", "<what> <element-shape> <path> [gh api arguments...]",
             [[], ["label", SHAPE], ["label", SHAPE, "-x"], ["label", SHAPE, ""]]),
            ("github_api_read_releases", "<repository>", [[], ["one", "two"]]),
        ):
            for argv in args:
                with self.subTest(name=name, argv=argv):
                    self.assertEqual(self.shell(name, *argv), (1, "", f"::error::usage: {name} {usage}\n"))
        self.assertEqual(self.calls(), [])

    def test_private_workspace_and_retry_in_same_caller(self):
        alias = self.root / "linked 'temp' $dir"
        alias.symlink_to(self.tmp, target_is_directory=True)
        canary = self.root / "keep"
        canary.write_bytes(b"unrelated")
        link = self.tmp / "unrelated link"
        link.symlink_to(canary)
        snapshot = [metadata(path) for path in (alias, link, canary)]
        self.responses((http("{}", 503), 1, ""), http('[{"id":1}]'))
        script = '''trap 'echo caller >> "$FIXTURE/exit"' EXIT
trap ':' HUP INT TERM
trap -p > "$FIXTURE/before"
set -f
IFS=:
github_api_read_list "the runs" true "$1" && exit 99
github_api_read_list "the runs" true "$1"
[[ $IFS == : && $- == *f* ]]
trap -p > "$FIXTURE/after"'''
        rc, out, err = self.shell(ENDPOINT, script=script, env={"TMPDIR": str(alias)})
        self.assertEqual((rc, json.loads(out), err), (0, [{"id": 1}], "::error::cannot read the runs (503)\n"))
        self.assertEqual((self.fixture / "before").read_bytes(), (self.fixture / "after").read_bytes())
        self.assertEqual((self.fixture / "exit").read_text(), "caller\n")
        self.assertEqual([metadata(path) for path in (alias, link, canary)], snapshot)
        self.assertEqual(canary.read_bytes(), b"unrelated")

    def test_temp_and_local_tool_failures(self):
        self.responses(http("{}"))
        self.stub("mktemp", "exit 28\n")
        self.assertEqual(self.shell("github_api_read", "tag", SHAPE, ENDPOINT), (1, "", ""))
        self.assertEqual(self.shell("github_api_read_list", "tags", SHAPE, ENDPOINT), (1, "", ""))
        self.assertEqual(self.calls(), [])
        self.stub("mktemp", 'exec "$REAL_MKTEMP" "$@"\n')
        # Simulate a local read error *after* sed has delivered a valid-looking body.
        self.stub("sed", '"$REAL_SED" "$@"\ncase "$*" in */answer) exit 23 ;; esac\n')
        rc, out, err = self.shell("github_api_read", "tag", SHAPE, ENDPOINT)
        self.assertEqual((rc, out, err), (1, "", "::error::cannot read tag (200, but not one JSON document)\n"))

    def test_dash_leading_relative_tmpdir_is_used_and_cleaned(self):
        relative = self.root / "-rel"
        relative.mkdir(mode=0o700)
        self.responses(http('{"id":1}'))
        self.assertEqual(self.shell("github_api_read", "tag", SHAPE, ENDPOINT, env={"TMPDIR": relative.name}),
                         (0, '{"id":1}', ""))
        self.assertEqual(self.calls(), [["api", "--include", ENDPOINT]])
        self.assertEqual(list(relative.iterdir()), [])

    def test_invalid_temp_path_is_never_written_or_removed(self):
        outside = self.root / "github-api.0123456789"
        outside.mkdir()
        canary = outside / "answer"
        canary.write_text("untouched")
        link = self.tmp / "github-api.0123456789"
        link.symlink_to(outside, target_is_directory=True)
        wrong_leaf = self.tmp / "held"
        wrong_leaf.mkdir()
        missing = self.tmp / "github-api.9876543210"
        self.stub("mktemp", 'printf "%s\\n" "$CREATED"\n')
        protected = (link, outside, canary, wrong_leaf)
        snapshot = [metadata(path) for path in protected]
        for path in (link, outside, self.tmp / ".." / outside.name, wrong_leaf, missing):
            with self.subTest(path=path):
                self.assertEqual(self.shell("github_api_read", "tag", SHAPE, ENDPOINT,
                                            env={"CREATED": str(path)}),
                                 (1, "", "::error::mktemp did not return a private GitHub API directory\n"))
                self.assertEqual(self.calls(), [])
                self.assertEqual([metadata(p) for p in protected], snapshot)
                self.assertEqual(canary.read_text(), "untouched")
                self.assertFalse(missing.exists())

    def test_pages_in_request_order_with_options_and_existing_query(self):
        first = list(range(100))
        for path, sep, pages in ((ENDPOINT, "?", [[]]),
                                 (ENDPOINT, "?", [first, []]),
                                 (ENDPOINT + "?state=open", "&", [first, first[::-1], [999]])):
            with self.subTest(endpoint=path, pages=len(pages)):
                self.responses(*(http(json.dumps(page)) for page in pages))
                rc, out, err = self.shell("github_api_read_list", "runs", 'type == "number"', path,
                                          "--method", "GET", script='set -Cf; "$@"')
                self.assertEqual((rc, err), (0, ""))
                self.assertEqual(json.loads(out), [item for page in pages for item in page])
                self.assertEqual(self.calls(), [
                    ["api", "--include", f"{path}{sep}per_page=100&page={n}", "--method", "GET"]
                    for n in range(1, len(pages) + 1)])

    def test_bad_later_page_publishes_no_prefix(self):
        for bad, reason in ((http("{}"), "200, but not the expected answer"),
                            (http(json.dumps([1] * 101)), "200, but not the expected answer"),
                            (http('[1,"string"]'), "200, but not the expected answer"),
                            (http("[1] []"), "200, but not one JSON document"),
                            ((http("[]"), 7, ""), "200, but gh failed")):
            with self.subTest(reason=reason, bad=bad):
                self.responses(http(json.dumps([1] * 100)), bad)
                self.assertEqual(self.shell("github_api_read_list", "runs", 'type == "number"', ENDPOINT),
                                 (1, "", f"::error::cannot read runs ({reason})\n"))
                self.assertEqual(len(self.calls()), 2)

    def test_last_permitted_page_must_be_short(self):
        full = http(json.dumps(list(range(100))))
        for last, accepted in ((http("[42]"), True), (full, False)):
            with self.subTest(accepted=accepted):
                self.responses(*([full] * 99), last)
                rc, out, err = self.shell("github_api_read_list", "runs", "true", ENDPOINT)
                if accepted:
                    self.assertEqual((rc, err), (0, ""))
                    self.assertEqual(json.loads(out), list(range(100)) * 99 + [42])
                else:
                    self.assertEqual((rc, out, err), (1, "", "::error::cannot read runs (more than 100 pages of 100)\n"))
                self.assertEqual(len(self.calls()), 100)

    def test_join_error_does_not_publish_partial_json(self):
        self.responses(http("[1]"))
        self.stub("jq", '''case "$*" in
    *'add // []'*) printf '[]'; exit 4 ;;
esac
exec "$REAL_JQ" "$@"
''')
        self.assertEqual(self.shell("github_api_read_list", "runs", "true", ENDPOINT),
                         (1, "", "::error::cannot read runs (its pages could not be joined)\n"))

    def test_output_count_and_cleanup_errors_propagate(self):
        self.responses(http("{}"))
        self.stub("cat", '''case "$*" in */body) exit 24 ;; esac
exec "$REAL_CAT" "$@"
''')
        self.assertEqual(self.shell("github_api_read", "tag", SHAPE, ENDPOINT),
                         (1, "", "::error::cannot read tag (the answer could not be passed on)\n"))
        self.stub("cat", 'exec "$REAL_CAT" "$@"\n')
        for status in (0, 25):
            self.responses(http("[]"))
            self.stub("jq", f'if [ "$1" = length ]; then exit {status}; fi\nexec "$REAL_JQ" "$@"\n')
            self.assertEqual(self.shell("github_api_read_list", "runs", "true", ENDPOINT),
                             (1, "", "::error::cannot read runs (its page could not be counted)\n"))
        self.responses(http("{}"))
        self.stub("rm", '"$REAL_RM" "$@"\nexit 26\n')
        self.assertEqual(self.shell("github_api_read", "tag", SHAPE, ENDPOINT), (1, "{}", ""))

    def test_releases_shape_and_promotion_pipeline(self):
        rows = [release("v1.9.0"), release("v1.10.0"), release("v2.0.0", draft=True),
                release("v3.0.0-rc.1", prerelease=True)]
        self.responses(http(json.dumps(rows)))
        self.assertEqual(self.shell(script='''rows=$(github_api_read_releases example/project)
newest=$(release_newest_final "$rows")
release_is_newer 1.10.1 "$newest"
printf '%s' "$newest"'''), (0, "1.10.0", ""))
        self.assertEqual(self.calls(), [["api", "--include", ENDPOINT + "?per_page=100&page=1"]])
        self.responses(http(json.dumps(rows)))
        rc, out, err = self.shell("github_api_read_releases", "example/project")
        self.assertEqual((rc, json.loads(out), err), (0, rows, ""))
        for row in (None, {}, release(7), release("v1.0.0", draft=0), release("v1.0.0", prerelease="false")):
            with self.subTest(row=row):
                self.responses(http(json.dumps([rows[0], row])))
                self.assertEqual(self.shell("github_api_read_releases", "example/project"), (1, "",
                                 "::error::cannot read the releases of example/project (200, but not the expected answer)\n"))

    def test_signal_during_read_or_second_page_then_retry(self):
        # The fixture signals its private foreground group while the read owns
        # files. Signal again from rm to exercise interruption during cleanup.
        self.stub("rm", 'if [ -f "$FIXTURE/1.signal" ] || [ -f "$FIXTURE/2.signal" ]; then kill -s TERM 0; fi\n'
                        'exec "$REAL_RM" "$@"\n')
        for sig in SIGNALS:
            for paginated in (False, True):
                with self.subTest(sig=sig, paginated=paginated):
                    if paginated:
                        self.responses(http(json.dumps([1] * 100)), http("[]"))
                    else:
                        self.responses(http("{}"))
                    n = 2 if paginated else 1
                    (self.fixture / f"{n}.signal").write_text(sig.name[3:] + "\n")
                    name = "github_api_read_list" if paginated else "github_api_read"
                    rc, out, _ = self.shell(name, "read", "true", ENDPOINT, script='trap ":" HUP INT TERM; "$@"')
                    self.assertEqual((rc, out), (128 + sig, ""))
                    self.assertEqual(len(self.calls()), n)
                    self.responses(http("{}"))
                    self.assertEqual(self.shell("github_api_read", "retry", SHAPE, ENDPOINT), (0, "{}", ""))

    def test_signal_after_directory_creation_before_mktemp_returns(self):
        self.stub("mktemp", '''dir=$("$REAL_MKTEMP" "$@")
kill -s HUP 0
printf '%s\n' "$dir"
''')
        self.assertEqual(self.shell("github_api_read", "read", SHAPE, ENDPOINT,
                                    script='trap ":" HUP; "$@"')[:2], (129, ""))
        self.assertEqual(self.calls(), [])

    def test_signals_ignored_by_caller_allow_read_to_finish(self):
        self.stub("mktemp", '''dir=$("$REAL_MKTEMP" "$@")
if [ -n "${MKTEMP_SIGNAL:-}" ]; then kill -s "$MKTEMP_SIGNAL" 0; fi
printf '%s\\n' "$dir"
''')
        for sig in SIGNALS:
            name = sig.name[3:]
            for during_mktemp in (False, True):
                with self.subTest(sig=sig, during_mktemp=during_mktemp):
                    body = '{"id":1}'
                    self.responses(http(body))
                    if not during_mktemp:
                        (self.fixture / "1.signal").write_text(name + "\n")
                    self.assertEqual(self.shell(name, "github_api_read", "tag", SHAPE, ENDPOINT,
                                                script='trap "" "$1"; shift; "$@"',
                                                env={"MKTEMP_SIGNAL": name if during_mktemp else ""}),
                                     (0, body, ""))
                    self.assertEqual(self.calls(), [["api", "--include", ENDPOINT]])

    def test_newest_final_ignores_drafts_prereleases_and_nonfinal_tags(self):
        invalid = ["1.2.3", "v1.2", "v1.2.3.4", "v01.2.3", "v1.02.3", "v1.2.03",
                   "v3.0.0-dev.1", "v3.0.0-beta.1", "v3.0.0-rc.1", "v3.0.0+build",
                   "V3.0.0", " v3.0.0", "v3.0.0\n", "v３.0.0"]
        excluded = [release(tag) for tag in invalid] + [release("v9.0.0", draft=True),
                                                         release("v8.0.0", prerelease=True)]
        for rows, expected in (([], ""), (excluded, ""), ([release("v0.0.0")], "0.0.0"),
                               (excluded + [release("v1.10.11"), release("v1.2.99"), release("v1.10.2")], "1.10.11")):
            with self.subTest(expected=expected):
                self.assertEqual(self.shell("release_newest_final", json.dumps(rows)), (0, expected + "\n", ""))

    def test_newest_final_requires_one_well_formed_release_list(self):
        for value in ("", "{", "{}", "null", "[] []", "[{}]", '[{"tag_name":"v2.0.0","draft":false}]',
                      json.dumps([release("v1.0.0"), release("v2.0.0", draft="false")])):
            with self.subTest(value=value):
                rc, out, _ = self.shell("release_newest_final", value)
                self.assertNotEqual(rc, 0)
                self.assertEqual(out, "")

    def test_release_function_arity_and_parser_failures(self):
        for args in (("release_newest_final",), ("release_newest_final", "[]", "[]"),
                     ("release_is_newer", "1.0.0"), ("release_is_newer", "1.0.0", "", "extra")):
            self.assertEqual(self.shell(*args), (1, "", ""))
        self.stub("jq", "exit 27\n")
        self.assertEqual(self.shell("release_newest_final", "[]"), (27, "", ""))
        self.assertEqual(self.shell("release_is_newer", "1.0.1", "1.0.0"), (27, "", ""))

    def test_version_decisions_use_canonical_exact_decimal_components(self):
        # jq 1.6 rounds these adjacent decimals to the same floating-point
        # number on conversion. Compare the exact digits to keep them ordered.
        high = "9" * 80
        adjacent = high[:-1] + "8"
        for prefix in ("", "0.", "0.0."):
            suffix = ".0" * (2 - prefix.count("."))
            newer, older = (prefix + v + suffix for v in (high, adjacent))
            self.assertEqual(self.shell("release_newest_final", json.dumps([release("v" + newer), release("v" + older)])),
                             (0, newer + "\n", ""))
            self.assertEqual(self.shell("release_is_newer", newer, older), (0, "", ""))
            self.assertEqual(self.shell("release_is_newer", older, newer), (1, "", ""))
        for candidate, newest, rc in (("0.0.0", "", 0), ("1.10.0", "1.9.99", 0),
                                      ("2.0.0", "1.99.99", 0), ("1.2.3", "1.2.3", 1),
                                      ("1.9.99", "1.10.0", 1)):
            self.assertEqual(self.shell("release_is_newer", candidate, newest), (rc, "", ""))
        for bad in ("", "v1.2.3", "1.02.3", "1.2.3.4", "1.2", "1.2.-3", "1.2.3\n", "1e3.0.0", "1.2.3-rc.1"):
            for candidate, newest in ((bad, ""), (bad, "0.0.0"), ("2.0.0", bad)):
                if not newest and candidate == "2.0.0":
                    continue  # An empty newest value is the documented first release.
                with self.subTest(candidate=candidate, newest=newest):
                    rc, out, _ = self.shell("release_is_newer", candidate, newest)
                    self.assertNotEqual(rc, 0)
                    self.assertEqual(out, "")

    def test_wrapper_resolves_relative_path_and_isolates_python(self):
        # A relative invocation gives CDPATH an opportunity to pick a different checkout.
        scripts = self.root / "scripts"
        scripts.mkdir()
        name = "test:lib-github-api-releases"
        shutil.copy2(ROOT / "scripts" / name, scripts / name)
        entry = self.root / "tests/scripts/test_lib_github_api_releases.py"
        entry.parent.mkdir(parents=True)
        entry.touch()
        decoy = self.root / "other"
        (decoy / "scripts").mkdir(parents=True)
        poison = self.root / "startup"
        poison.write_text('echo startup >> "$UNEXPECTED"\n')
        self.stub("python3", "exit 1\n")
        self.stub("python3.11", r'''if [ "$3" = "-c" ]; then exit 0; fi
[ -z "${PYTHONPATH+x}" ]
printf '%s\0' "$@" > "$FIXTURE/python-args"
exit 37
''')
        self.assertEqual(self.invoke([f"scripts/{name}", "a b", "*"], env={
            "CDPATH": str(decoy), "PYTHONPATH": str(decoy), "BASH_ENV": str(poison),
        }), (37, "", ""))
        args = (self.fixture / "python-args").read_bytes().decode().split("\0")
        self.assertEqual(len(args), 6)
        self.assertEqual(args[:2], ["-P", "-B"])
        self.assertTrue(Path(args[2]).is_file(), f"wrapper selected {args[2]!r}")
        self.assertTrue(entry.samefile(args[2]))
        self.assertEqual(args[3:], ["a b", "*", ""])

    def test_wrapper_requires_python_3_11_or_newer(self):
        self.stub("python3", '''[ "$3" = "-c" ] && exit 1
exit 38
''')
        runner = ROOT / "scripts/test:lib-github-api-releases"
        self.assertEqual(self.invoke([str(runner)]),
                         (2, "", "test:lib-github-api-releases requires Python 3.11 or newer on PATH.\n"))


@unittest.skipUnless(Path("/opt/homebrew/bin/bash").is_file(), "Homebrew Bash is unavailable")
class HomebrewBash(SystemBash):
    bash = "/opt/homebrew/bin/bash"


if __name__ == "__main__":
    unittest.main()
