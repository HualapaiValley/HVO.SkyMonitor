"""Offline contract tests for the release-bundled time-data updater."""

import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
UPDATE = Path("scripts/time-data:update")
TIME_DATA = Path("src/HVO.SkyMonitor.CameraAgent.Common/OrbitalPlanning/TimeData")
TEST_PROJECT = Path("tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj")
TEST_FILTER = "FullyQualifiedName~HVO.SkyMonitor.CameraAgent.Tests.OrbitalPlanning.CameraAgentBundledTimeDataTests"
EOP = "finals2000A.daily.extended"
LEAP = "leap-seconds.list"
PROVENANCE = "provenance.json"
SNAPSHOT = (EOP, LEAP, PROVENANCE)
USNO = "https://maia.usno.navy.mil"
EOP_URL = f"{USNO}/ser7/{EOP}"
CHECKSUMS_URL = f"{USNO}/ser7/checksums.sha512"
TERMS_URL = f"{USNO}/products/daily.htm"
LEAP_URL = f"https://hpiers.obspm.fr/iers/bul/bulc/ntp/{LEAP}"
EOP_TERMS = "Distribution Statement A. Approved for public release: distribution unlimited."
LEAP_TERMS = "This file is in the public domain."
RETRIEVED = "2026-11-19T02:26:37Z"
RESPONSES = {
    EOP_URL: (EOP, "Wed, 18 Nov 2026 17:07:24 GMT", 8 * 1024 * 1024),
    CHECKSUMS_URL: ("checksums.sha512", "", 64 * 1024),
    TERMS_URL: ("daily.htm", "", 8 * 1024 * 1024),
    LEAP_URL: (LEAP, "Mon, 06 Jul 2026 07:54:11 GMT", 64 * 1024),
}

# Four fixed-column rows, with Bulletin B values in the first two and A predictions in the last two.
EOP_BYTES = (
    b"24 1 1 60310.00 I  0.136912 0.000012  0.202190 0.000019  I 0.0087837 0.0000084"
    b"  0.2375 0.0072  I     0.295    0.318    -0.095    0.140  0.136894  0.202185  0.0087572\n"
    b"24 1 2 60311.00 I  0.134902 0.000009  0.202519 0.000017  I 0.0084956 0.0000085"
    b"  0.3367 0.0056  I     0.306    0.390    -0.093    0.075  0.134917  0.202555  0.0084757\n"
    b"261119 61363.00 P  0.115574 0.000607  0.329895 0.000425  P-0.0748248 0.0000273\n"
    b"261120 61364.00 P  0.114403 0.000901  0.330866 0.000700  P-0.0765608 0.0000344\n"
)
EOP_DIGEST = hashlib.sha512(EOP_BYTES).hexdigest()
TERMS_HTML = b"<h3>Distribution Statement A.</h3>\n<p>Approved for public release: distribution unlimited.</p>\n"
LEAP_DIGEST = hashlib.sha1(b"40039488004007750400364469760036369221760037", usedforsecurity=False).hexdigest()
LEAP_BYTES = (
    f"#\t{LEAP_TERMS}\r\n"
    "#$\t4003948800 # updated\r\n"
    "#@\t4007750400 # expires\r\n"
    "3644697600\t36 # 2015\r\n"
    "3692217600  37 # 2017\r\n"
    f"#h\t{' '.join(LEAP_DIGEST[i:i + 8] for i in range(0, 40, 8))}\r\n"
).encode("ascii")

TOOLS = r"""
import hashlib
import json
import os
from pathlib import Path
import sys

tool = Path(sys.argv[1]).name
args = sys.argv[2:]
serve = Path(os.environ["TD_SERVE"])
target = Path(os.environ["TD_TARGET"])


def log(**data):
    with Path(os.environ["TD_LOG"]).open("a", encoding="utf-8") as output:
        print(json.dumps({"tool": tool, **data}), file=output)


if tool == "curl":
    url = args[-1]
    filename, modified, _ = json.loads(os.environ["TD_RESPONSES"])[url]
    output = Path(args[args.index("--output") + 1])
    headers = Path(args[args.index("--dump-header") + 1])
    log(args=args, output=str(output))
    if url == os.environ.get("TD_FAILED_DOWNLOAD"):
        output.write_bytes(b"partial transfer")
        sys.exit(35)
    status = 302 if url == os.environ.get("TD_REDIRECT") else 200
    # curl --fail succeeds for 3xx responses, even when they include a body.
    header = f"HTTP/2 {status}\r\n"
    if modified:
        header += f"Last-Modified: {modified}\r\n"
    if status == 302:
        header += "Location: https://example.invalid/redirect\r\n"
    if url == os.environ.get("TD_INTERIM_HEADER"):
        header = "HTTP/1.1 200 Connection established\r\nLast-Modified: invalid\r\n\r\n" + header
    headers.write_bytes((header + "\r\n").encode("ascii"))
    output.write_bytes((serve / filename).read_bytes())
elif tool in {"sha1sum", "sha256sum", "sha512sum", "shasum"}:
    if tool == "shasum":
        assert args[0] == "-a"
        algorithm = "sha" + args[1]
        args = args[2:]
    else:
        algorithm = tool.removesuffix("sum")
    data = Path(args[0]).read_bytes() if args else sys.stdin.buffer.read()
    digest = hashlib.new(algorithm, data, usedforsecurity=False).hexdigest()
    log(algorithm=algorithm)
    print(f"{digest}  {args[0] if args else '-'}")
    if algorithm == os.environ.get("TD_FAILED_CHECKSUM"):
        sys.exit(2)
elif tool == "mkdir":
    import signal
    import subprocess

    real_mkdir = os.environ["TD_REAL_MKDIR"]
    result = subprocess.run([real_mkdir, *args], check=False)
    if result.returncode == 0 and "-m" in args:
        os.kill(os.getppid(), signal.SIGTERM)
    sys.exit(result.returncode)
elif tool == "mv":
    source, destination = map(Path, args[-2:])
    if destination.name == os.environ.get("TD_FAILED_PUBLISH") and source.read_bytes() == (
        serve / destination.name
    ).read_bytes():
        sys.exit("injected publication failure")
    real_mv = os.environ["TD_REAL_MV"]
    os.execv(real_mv, [real_mv, *args])
elif tool == "dotnet":
    log(
        args=args,
        cwd=str(Path.cwd()),
        files={path.name: hashlib.sha256(path.read_bytes()).hexdigest().upper()
               for path in target.iterdir() if path.is_file()},
        provenance=json.loads((target / "provenance.json").read_bytes()),
    )
    mode = os.environ.get("TD_VALIDATOR")
    if mode == "reject":
        sys.exit(23)
    if mode == "interrupt":
        import signal

        os.kill(os.getppid(), signal.SIGTERM)
    if mode == "overlap":
        import subprocess

        env = dict(os.environ, TD_VALIDATOR="reject")
        result = subprocess.run(
            [os.environ["TD_UPDATE"]], env=env, capture_output=True, text=True, timeout=15, check=False
        )
        log(overlap=result.returncode, stderr=result.stderr)
else:
    sys.exit(f"unexpected tool: {tool}")
"""

SHIM = '#!/bin/sh\nexec "$TD_PYTHON" -B "$TD_SHIM" "$0" "$@"\n'
DATE_SHIM = """#!/bin/sh
if [ "$#" -eq 2 ] && [ "$1" = "-u" ] && [ "$2" = "+%Y-%m-%dT%H:%M:%SZ" ]; then
    printf '%s\\n' "$TD_RETRIEVED"
else
    exec "$TD_REAL_DATE" "$@"
fi
"""


class TimeDataUpdateTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="td")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.repo = self.root / "release checkout's [test]"
        self.target = self.repo / TIME_DATA
        self.serve = self.root / "provider responses"
        self.tmp = self.root / "updater temp"
        self.bin = self.root / "bin"
        self.log = self.root / "calls.jsonl"
        for directory in (self.serve, self.tmp, self.bin):
            directory.mkdir(mode=0o700)

        # Clone only the updater's inputs, retaining the three real snapshot files in every scratch checkout.
        shutil.copytree(ROOT / TIME_DATA, self.target)
        for path in (UPDATE, TEST_PROJECT):
            copy = self.repo / path
            copy.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(ROOT / path, copy)
        self.stock_provenance = json.loads((ROOT / TIME_DATA / PROVENANCE).read_bytes())
        self.write_response(EOP, EOP_BYTES)
        self.write_response("checksums.sha512", f"{EOP_DIGEST}  {EOP}\n".encode("ascii"))
        self.write_response("daily.htm", TERMS_HTML)
        self.write_response(LEAP, LEAP_BYTES)

        # Only these local utilities and the fakes are visible to the updater. There is no fallback to host PATH.
        for tool in ("awk", "bash", "cp", "dirname", "jq", "mkdir", "mktemp", "mv", "rm", "touch", "wc"):
            (self.bin / tool).symlink_to(self.find_tool(tool))
        shim = self.root / "shim.py"
        shim.write_text(TOOLS, encoding="utf-8")
        for tool in ("curl", "dotnet", "sha1sum", "sha256sum", "sha512sum", "shasum"):
            self.install_shim(tool)
        self.install_shim("date", DATE_SHIM)
        self.env = {
            "PATH": str(self.bin),
            "TMPDIR": str(self.tmp),
            "LC_ALL": "C",
            "TZ": "Pacific/Honolulu",
            "TD_PYTHON": sys.executable,
            "TD_SHIM": str(shim),
            "TD_SERVE": str(self.serve),
            "TD_TARGET": str(self.target),
            "TD_LOG": str(self.log),
            "TD_RESPONSES": json.dumps(RESPONSES),
            "TD_RETRIEVED": RETRIEVED,
            "TD_UPDATE": str(self.repo / UPDATE),
            "TD_REAL_DATE": self.find_tool("date"),
            "TD_REAL_MKDIR": self.find_tool("mkdir"),
            "TD_REAL_MV": self.find_tool("mv"),
            "PYTHONWARNINGS": os.environ.get("PYTHONWARNINGS", "default"),
        }

    def install_shim(self, tool, source=SHIM):
        launcher = self.bin / tool
        launcher.unlink(missing_ok=True)
        launcher.write_text(source, encoding="utf-8")
        launcher.chmod(0o700)

    def find_tool(self, name):
        path = shutil.which(name)
        self.assertIsNotNone(path, f"{name} is required to run the offline updater tests")
        return os.path.abspath(path)

    def write_response(self, name, data):
        (self.serve / name).write_bytes(data)

    def invoke(self, *args, command=None, **env):
        self.log.unlink(missing_ok=True)
        paths_before = set(self.repo.rglob("*"))
        result = subprocess.run(
            [command or self.repo / UPDATE, *args], cwd=self.root, env=self.env | env,
            capture_output=True, text=True, timeout=30, check=False,
        )
        self.assertEqual(list(self.tmp.iterdir()), [], (result.stdout, result.stderr))
        self.assertEqual(set(self.repo.rglob("*")), paths_before, (result.stdout, result.stderr))
        calls = self.log.read_text(encoding="utf-8").splitlines() if self.log.exists() else []
        return result, [json.loads(call) for call in calls]

    def snapshot(self):
        return {name: (self.target / name).read_bytes() for name in SNAPSHOT if (self.target / name).is_file()}

    def metadata(self):
        metadata = {}
        for name in SNAPSHOT:
            path = self.target / name
            if path.is_file():
                info = path.stat()
                metadata[name] = (info.st_ino, info.st_mtime_ns, stat.S_IMODE(info.st_mode))
        return metadata

    def assert_rejected(self, message=None, *args, status=1, validators=0, **env):
        contents = self.snapshot()
        metadata = self.metadata()
        result, calls = self.invoke(*args, **env)
        self.assertEqual(result.returncode, status, (result.stdout, result.stderr))
        if message is not None:
            self.assertIn(message, result.stderr)
        self.assertNotIn("Bundled time data updated", result.stdout)
        self.assertEqual(self.snapshot(), contents)
        self.assertEqual(sum(call["tool"] == "dotnet" for call in calls), validators, calls)
        after = self.metadata()
        if validators:
            # Restored mtimes must be fresh so the next incremental build copies the original data back.
            self.assertEqual({name: details[2] for name, details in after.items()},
                             {name: details[2] for name, details in metadata.items()})
            for name in contents:
                self.assertGreater(after[name][1], metadata[name][1], name)
        else:
            self.assertEqual(after, metadata)
        return result, calls

    def assert_provenance_shape(self, actual, stock):
        self.assertIs(type(actual), type(stock))
        if isinstance(stock, dict):
            self.assertEqual(actual.keys(), stock.keys())
            for key in stock:
                with self.subTest(field=key):
                    if key == "lastModifiedUtc":
                        self.assertIsInstance(actual[key], (str, type(None)))
                        self.assertIsInstance(stock[key], (str, type(None)))
                    else:
                        self.assert_provenance_shape(actual[key], stock[key])

    def expected_provenance(self, *, without_leap_header=False):
        expected = {"schema": "hvo-bundled-time-data-v1"}
        for key, name, data, url, modified, algorithm, digest, checksum_url, terms, terms_url in (
            ("earthOrientation", EOP, EOP_BYTES, EOP_URL, "2026-11-18T17:07:24Z",
             "SHA-512", EOP_DIGEST, CHECKSUMS_URL, EOP_TERMS, TERMS_URL),
            ("leapSeconds", LEAP, LEAP_BYTES, LEAP_URL, None if without_leap_header else "2026-07-06T07:54:11Z",
             "SHA-1 (#h)", LEAP_DIGEST, LEAP_URL, LEAP_TERMS, LEAP_URL),
        ):
            expected[key] = {
                "file": name,
                "product": self.stock_provenance[key]["product"],
                "sourceUrl": url,
                "retrievedUtc": RETRIEVED,
                "lastModifiedUtc": modified,
                "lengthBytes": len(data),
                "sha256": hashlib.sha256(data).hexdigest().upper(),
                "providerChecksum": {"algorithm": algorithm, "value": digest, "sourceUrl": checksum_url},
                "terms": terms,
                "termsUrl": terms_url,
            }
        return expected

    def test_publishes_verified_pair_and_deterministic_provenance(self):
        expected = self.expected_provenance()
        original = self.snapshot()
        result, calls = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stderr, "")
        self.assertEqual(result.stdout.splitlines(), [
            f"Bundled time data updated (retrieved {RETRIEVED}).",
            "  Earth orientation: final to 2024-01-02, predicted to 2026-11-20",
            "  Leap seconds: expires 2027-01-01T00:00:00Z (exclusive)",
            f"Review and commit {TIME_DATA}.",
        ])
        snapshot = self.snapshot()
        self.assertEqual(snapshot[EOP], EOP_BYTES)
        self.assertEqual(snapshot[LEAP], LEAP_BYTES)
        for name in SNAPSHOT:
            self.assertNotEqual(snapshot[name], original[name], name)
        provenance = json.loads(snapshot[PROVENANCE])
        self.assert_provenance_shape(provenance, self.stock_provenance)
        self.assertEqual(provenance, expected)

        requests = [call for call in calls if call["tool"] == "curl"]
        self.assertEqual([call["args"][-1] for call in requests], list(RESPONSES))
        for request in requests:
            args = request["args"]
            self.assertIn(args[0], ("--disable", "-q"))
            self.assertEqual(args[args.index("--proto") + 1], "=https")
            self.assertEqual(args[args.index("--max-filesize") + 1], str(RESPONSES[args[-1]][2]))
            for flag in ("--tlsv1.2", "--fail", "--connect-timeout", "--max-time"):
                self.assertIn(flag, args)
            self.assertTrue({"--location", "-L", "--insecure", "-k"}.isdisjoint(args))
            self.assertTrue(Path(request["output"]).is_relative_to(self.tmp))
        self.assertEqual(calls[-1], {
            "tool": "dotnet",
            "args": ["test", str(self.repo / TEST_PROJECT), "--configuration", "Release",
                     "--filter", TEST_FILTER, "--nologo"],
            "cwd": str(self.repo),
            "files": {name: hashlib.sha256(content).hexdigest().upper() for name, content in snapshot.items()},
            "provenance": expected,
        })
        repeat, _ = self.invoke()
        self.assertEqual(repeat.returncode, 0, repeat.stderr)
        self.assertEqual(repeat.stdout, result.stdout)
        self.assertEqual(self.snapshot(), snapshot)

    def test_runs_from_a_relative_path_with_cdpath_and_spaces(self):
        result, calls = self.invoke(command=str(self.repo.relative_to(self.root) / UPDATE), CDPATH=str(self.root))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(calls[-1]["cwd"], str(self.repo))

    def test_rejects_unexpected_arguments_before_downloading(self):
        for args in (("--help",), ("unexpected", "extra"), ("",)):
            with self.subTest(args=args):
                _, calls = self.assert_rejected("Usage:", *args, status=64)
                self.assertEqual(calls, [])

    def test_rejects_failed_https_downloads(self):
        for url in RESPONSES:
            with self.subTest(url=url):
                _, calls = self.assert_rejected(f"download failed: {url}", TD_FAILED_DOWNLOAD=url)
                self.assertEqual(calls[-1]["args"][-1], url)

    def test_rejects_http_redirect_even_with_usable_body(self):
        self.assert_rejected(f"expected HTTP 200: {EOP_URL}", TD_REDIRECT=EOP_URL)

    def test_rejects_empty_and_oversized_downloads(self):
        for content in (b"", b"x" * (RESPONSES[LEAP_URL][2] + 1)):
            with self.subTest(length=len(content)):
                self.write_response(LEAP, content)
                self.assert_rejected(f"unexpected size {len(content)} bytes: {LEAP_URL}")

    def test_allows_absent_last_modified_from_final_response(self):
        responses = RESPONSES | {LEAP_URL: (LEAP, "", RESPONSES[LEAP_URL][2])}
        result, _ = self.invoke(TD_RESPONSES=json.dumps(responses), TD_INTERIM_HEADER=LEAP_URL)
        self.assertEqual(result.returncode, 0, result.stderr)
        provenance = json.loads(self.snapshot()[PROVENANCE])
        self.assert_provenance_shape(provenance, self.stock_provenance)
        self.assertEqual(provenance, self.expected_provenance(without_leap_header=True))

    def test_rejects_invalid_last_modified(self):
        responses = RESPONSES | {EOP_URL: (EOP, "tomorrow", RESPONSES[EOP_URL][2])}
        self.assert_rejected(f"invalid Last-Modified: {EOP_URL}", TD_RESPONSES=json.dumps(responses))

    def test_rejects_either_provider_checksum_mismatch(self):
        for name, contents, message in (
            (EOP, EOP_BYTES + b"\n", "does not match its published SHA-512"),
            (LEAP, LEAP_BYTES.replace(b"3692217600  37", b"3692217600  38"), "does not match its #h hash"),
        ):
            with self.subTest(file=name):
                original = (self.serve / name).read_bytes()
                self.write_response(name, contents)
                self.assert_rejected(f"{name} {message}")
                self.write_response(name, original)

    def test_rejects_missing_duplicate_and_malformed_provider_checksums(self):
        for case, listing, message in (
            ("missing", f"{EOP_DIGEST}  other-file\n", "does not list"),
            ("duplicate", f"{EOP_DIGEST}  {EOP}\n{EOP_DIGEST} *{EOP}\n", "does not list"),
            ("malformed", f"1234  {EOP}\n", "SHA-512 is malformed"),
        ):
            with self.subTest(provider="USNO", case=case):
                self.write_response("checksums.sha512", listing.encode("ascii"))
                self.assert_rejected(message)
        self.write_response("checksums.sha512", f"{EOP_DIGEST}  {EOP}\n".encode("ascii"))
        data, leap_hash = LEAP_BYTES.split(b"#h")
        for suffix, message in (
            (b"", "does not carry exactly one #h"),
            (b"#h" + leap_hash + b"#h" + leap_hash, "does not carry exactly one #h"),
            (b"#h 1234\n", "#h hash is malformed"),
        ):
            with self.subTest(provider="IERS", suffix=suffix):
                self.write_response(LEAP, data + suffix)
                self.assert_rejected(message)

    def test_accepts_binary_mode_checksum_and_shasum_fallback(self):
        self.write_response("checksums.sha512", f"{EOP_DIGEST} *{EOP}\r\n".encode("ascii"))
        for tool in ("sha1sum", "sha256sum", "sha512sum"):
            (self.bin / tool).unlink()
        result, calls = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual([call["algorithm"] for call in calls if call["tool"] == "shasum"],
                         ["sha512", "sha1", "sha256", "sha256"])
        self.assertEqual(json.loads(self.snapshot()[PROVENANCE]), self.expected_provenance())

    def test_rejects_checksum_tool_failures_even_when_the_digest_was_printed(self):
        for algorithm in ("sha512", "sha1", "sha256"):
            with self.subTest(algorithm=algorithm):
                self.assert_rejected("could not calculate", TD_FAILED_CHECKSUM=algorithm)

    def test_rejects_missing_or_mismatched_usno_terms(self):
        for page in (
            b"<p>Provider terms unavailable</p>",
            TERMS_HTML.replace(b"unlimited", b"restricted"),
            TERMS_HTML.replace(b"</h3>", b"</h3><p>Previous statement follows.</p>"),
            b"<!--\n" + TERMS_HTML + b"--><p>Current terms restrict distribution.</p>\n",
        ):
            with self.subTest(page=page):
                self.write_response("daily.htm", page)
                self.assert_rejected("no longer carries the expected distribution statement")

    def test_rejects_missing_or_mismatched_iers_terms_even_with_valid_hash(self):
        for statement in (b"", b"This file is not in the public domain.",
                          b'Previous terms: "This file is in the public domain."'):
            with self.subTest(statement=statement):
                self.write_response(LEAP, LEAP_BYTES.replace(LEAP_TERMS.encode("ascii"), statement))
                self.assert_rejected("no longer states that it is in the public domain")

    def test_keeps_existing_files_when_coverage_summary_cannot_be_computed(self):
        invalid = LEAP_BYTES.replace(b"4007750400", b"not-a-date")
        digest = hashlib.sha1(b"4003948800not-a-date364469760036369221760037", usedforsecurity=False).hexdigest()
        data, _ = invalid.split(b"#h")
        self.write_response(LEAP, data + b"#h " + digest.encode("ascii") + b"\n")
        self.assert_rejected("invalid leap-second expiry")

    def test_validator_failure_restores_all_original_bytes_and_modes(self):
        for name in SNAPSHOT:
            os.utime(self.target / name, (1_600_000_000, 1_600_000_000))
        (self.target / LEAP).chmod(0o660)
        result, calls = self.assert_rejected("validators rejected", TD_VALIDATOR="reject", validators=1)
        self.assertIn("restored the previous snapshot", result.stderr)
        self.assertEqual(calls[-1]["provenance"], self.expected_provenance())

    def test_interruption_restores_a_missing_original_as_missing(self):
        (self.target / LEAP).unlink()
        for name in (EOP, PROVENANCE):
            os.utime(self.target / name, (1_600_000_000, 1_600_000_000))
        self.assert_rejected("restored the previous snapshot", status=143, TD_VALIDATOR="interrupt", validators=1)

    def test_interruption_during_staging_acquisition_cleans_up(self):
        self.install_shim("mkdir")
        self.assert_rejected(status=143)

    def test_recovers_from_partial_publication_without_replacing_untouched_files(self):
        self.install_shim("mv")
        contents = self.snapshot()
        metadata = self.metadata()
        result, calls = self.invoke(TD_FAILED_PUBLISH=LEAP)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn(f"could not publish {LEAP}", result.stderr)
        self.assertIn("restored the previous snapshot", result.stderr)
        self.assertFalse(any(call["tool"] == "dotnet" for call in calls))
        self.assertEqual(self.snapshot(), contents)
        for name in (LEAP, PROVENANCE):
            self.assertEqual(self.metadata()[name], metadata[name])

    def test_does_not_use_or_remove_an_existing_temporary_symlink(self):
        sentinel = self.root / "unrelated file"
        sentinel.write_bytes(b"leave this alone")
        temporary = self.target / f"{EOP}.tmp"
        temporary.symlink_to(sentinel)
        result, _ = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue(temporary.is_symlink())
        self.assertEqual(sentinel.read_bytes(), b"leave this alone")

    def test_rejects_nonregular_snapshot_destinations(self):
        (self.target / LEAP).unlink()
        (self.target / LEAP).mkdir()
        self.assert_rejected(f"not a regular snapshot file: {LEAP}")

    def test_refuses_overlapping_installation_while_validator_is_running(self):
        result, calls = self.invoke(TD_VALIDATOR="overlap")
        self.assertEqual(result.returncode, 0, result.stderr)
        validator_calls = [call for call in calls if call["tool"] == "dotnet"]
        self.assertEqual(len(validator_calls), 2, validator_calls)
        self.assertEqual(validator_calls[-1]["overlap"], 1)
        self.assertIn("could not acquire the snapshot staging directory", validator_calls[-1]["stderr"])
        self.assertEqual(json.loads(self.snapshot()[PROVENANCE]), self.expected_provenance())


if __name__ == "__main__":
    unittest.main()
