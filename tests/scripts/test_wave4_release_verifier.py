"""Synthetic exact-release checks. The gh shim records requests without network access."""

import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import wave4_release_verifier


ROOT = Path(__file__).resolve().parents[2]
COMMAND = ROOT / "scripts/verify:wave4-release-assets"
SCHEMA = json.loads((ROOT / "docs/silo-qualification/wave4-silo-qualification-evidence.schema.json").read_bytes())
TAG = "v0.10.0-beta.1"
COMMIT = "a" * 40
SILO_REPO = "docker.io/pgsty/silo"
SILO_INDEX = "sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329"
SILO_PLATFORMS = [
    {
        "platform": "linux/amd64",
        "manifestDigest": "sha256:6f48a60830eb101e19f955124914554d73c4a4721396d3d13d61634e1396eadf",
        "configDigest": "sha256:f8cec3d6c63585d664c035acecfacb92dc974ab70c1f57a528d5baa3c224e082",
    },
    {
        "platform": "linux/arm64",
        "manifestDigest": "sha256:dad2a4bc279f9095d9835398dda266abd4f2f7486d0cb66a071951f1e4a6791d",
        "configDigest": "sha256:66e09caa8c3e0e834de2202d9a4c45a9a0608f63ab2061a8f3953ae23fc135e7",
    },
]
CAMERA_REPO = "ghcr.io/hualapaivalley/skymonitor-cameraagent"
CAMERA_DIGEST = "sha256:" + "b" * 64
STATE_CONTRACT = "cameraagent-silo-state-v1"
STATE_LABEL = "io.hvo.skymonitor.state-contract"
OWNER_CUT = "synthetic release-cut decision"
EVIDENCE = "receipts/wave4.json"
ASSETS = {
    "skymonitor-cameraagent-0.10.0-beta.1-linux-arm64.oci.tar": b"ARM64 image archive fixture",
    "hvo-sky-install-linux-x64": b"x64 installer fixture",
    "openngc-v20260501-p6-s5-r1.bundle.tar.gz": b"catalog fixture",
    "hvo-sky-install-linux-arm64": b"ARM64 installer fixture",
}

GH_SHIM = """#!/usr/bin/env python3
import json
import os
from pathlib import Path
import sys
import time

args = sys.argv[1:]
with Path(__file__).with_name("gh-requests.jsonl").open("a", encoding="utf-8") as log:
    log.write(json.dumps({"args": args, "cwd": os.getcwd()}) + "\\n")
subject = args[2]
if subject == os.environ.get("WAVE4_TEST_GH_TIMEOUT"):
    time.sleep(30)
if subject == os.environ.get("WAVE4_TEST_GH_FAIL"):
    print("synthetic provenance rejection", file=sys.stderr)
    sys.exit(23)
if subject == os.environ.get("WAVE4_TEST_GH_MUTATE"):
    with Path(subject).open("ab") as asset:
        asset.write(b"bytes changed during attestation")
if subject == "./SHA256SUMS" and (link := os.environ.get("WAVE4_TEST_RECEIPT_SYMLINK")):
    Path(link).symlink_to(Path(__file__).with_name("absent.json"))
print("synthetic provenance verified")
"""


def sha256(data):
    return hashlib.sha256(data).hexdigest()


class Wave4ReleaseVerifierTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory(prefix="wave4-"))).resolve()
        self.release_dir = self.root / "release assets"
        self.release_dir.mkdir(mode=0o700)
        self.receipt_path = self.root / EVIDENCE
        self.checksums = self.release_dir / "SHA256SUMS"
        self.manifest_path = self.release_dir / "release.json"
        self.gh = self.root / "fake gh"
        self.gh.write_text(GH_SHIM, encoding="utf-8")
        self.gh.chmod(0o700)
        self.gh_log = self.root / "gh-requests.jsonl"
        self.assets = dict(ASSETS)
        self.manifest = {
            "schemaVersion": 1,
            "version": TAG[1:],
            "tag": TAG,
            "prerelease": True,
            "commit": COMMIT,
            "stateContracts": {"cameraAgent": {"identity": {"writes": 1, "reads": {"min": 1, "max": 1}}}},
            "images": {
                "silo": {"repository": SILO_REPO, "digest": SILO_INDEX, "platforms": SILO_PLATFORMS},
                "cameraAgent": {"repository": CAMERA_REPO, "digest": CAMERA_DIGEST},
            },
        }
        for name, data in self.assets.items():
            (self.release_dir / name).write_bytes(data)
        self.write_manifest()

    def write_manifest(self, text=None):
        self.assets["release.json"] = (json.dumps(self.manifest) if text is None else text).encode("utf-8")
        self.manifest_path.write_bytes(self.assets["release.json"])
        self.write_checksums()

    def write_checksums(self):
        content = "".join(f"{sha256(data)}  {name}\n" for name, data in self.assets.items())
        self.checksums.write_bytes(content.encode("ascii"))

    def arguments(self, *args, with_evidence=True):
        evidence = ["--owner-release-cut-ref", OWNER_CUT, "--verification-evidence", EVIDENCE] if with_evidence else []
        return [
            "--release-dir", str(self.release_dir), "--release-commit", COMMIT, "--gh-bin", "./fake gh",
            *evidence, *args,
        ]

    def invoke(self, *args, code=0, verdict="pass", gh_environment=None, with_evidence=True):
        env = dict(os.environ)
        env.update(gh_environment or {})
        result = subprocess.run([COMMAND, *self.arguments(*args, with_evidence=with_evidence)],
                                cwd=self.root, env=env, capture_output=True, text=True, timeout=15)
        self.assertEqual(result.returncode, code, (result.stdout, result.stderr))
        receipt = json.loads(result.stdout)
        self.assertEqual(receipt["verdict"], verdict, receipt)
        if verdict != "pass":
            self.assertNotIn("release", receipt)
        return receipt

    def reject(self, *args, gh_environment=None, with_evidence=True):
        return self.invoke(*args, code=1, verdict="fail", gh_environment=gh_environment, with_evidence=with_evidence)

    def gh_requests(self):
        if not self.gh_log.exists():
            return []
        return [json.loads(line) for line in self.gh_log.read_text(encoding="utf-8").splitlines()]

    def assert_schema(self, value, rule):
        """Evaluate the keywords used by the release evidence definitions."""
        self.assertFalse(set(rule) - {"$ref", "type", "const", "pattern", "not", "maxLength",
                                      "required", "properties", "additionalProperties"})
        if "$ref" in rule:
            self.assert_schema(value, SCHEMA["$defs"][rule["$ref"].removeprefix("#/$defs/")])
        if "type" in rule:
            self.assertIs(type(value), {"object": dict, "string": str, "boolean": bool}[rule["type"]])
        if "const" in rule:
            self.assertIs(type(value), type(rule["const"]))
            self.assertEqual(value, rule["const"])
        if "pattern" in rule:
            self.assertRegex(value, rule["pattern"])
        if "not" in rule:
            with self.assertRaises(AssertionError):
                self.assert_schema(value, rule["not"])
        if "maxLength" in rule:
            self.assertLessEqual(len(value), rule["maxLength"])
        if "required" in rule:
            self.assertLessEqual(set(rule["required"]), value.keys())
        if rule.get("additionalProperties") is False:
            self.assertLessEqual(value.keys(), rule["properties"].keys())
        for key, property_rule in rule.get("properties", {}).items():
            if key in value:
                self.assert_schema(value[key], property_rule)

    def test_pass_follows_the_exact_attestation_commands_and_evidence_schema(self):
        receipt = self.invoke("--output", str(self.receipt_path))
        repository = "HualapaiValley/HVO.SkyMonitor"
        flags = [
            "--repo", repository,
            "--cert-identity", f"https://github.com/{repository}/.github/workflows/release.yml@refs/tags/{TAG}",
            "--source-ref", f"refs/tags/{TAG}", "--source-digest", COMMIT, "--deny-self-hosted-runners",
        ]
        commands = [["attestation", "verify", f"./{name}", *flags] for name in ("SHA256SUMS", *sorted(self.assets))]
        commands.append(["attestation", "verify", f"oci://{CAMERA_REPO}@{CAMERA_DIGEST}", "--bundle-from-oci", *flags])
        self.assertEqual(self.gh_requests(), [{"args": command, "cwd": str(self.release_dir)} for command in commands])
        self.assertIs(receipt["attestationsVerified"], True)
        self.assertEqual([check["args"] for check in receipt["attestations"]], commands)
        self.assertEqual(receipt["assetChecksums"], {name: sha256(data) for name, data in self.assets.items()})
        release = receipt["release"]
        self.assert_schema(release, SCHEMA["$defs"]["release"])
        self.assert_schema(release, SCHEMA["$defs"]["verifiedRelease"])
        self.assertEqual(release, {
            "tag": TAG, "stateContract": STATE_CONTRACT, "stockSiloIndexDigest": SILO_INDEX, "sourceCommit": COMMIT,
            "cameraAgentImageDigest": CAMERA_DIGEST, "checksumsSha256": sha256(self.checksums.read_bytes()),
            "checksumsVerified": True, "provenanceVerified": True, "ownerReleaseCutRef": OWNER_CUT,
            "verificationEvidence": EVIDENCE,
        })
        self.assertEqual(json.loads(self.receipt_path.read_bytes()), receipt)
        self.assertEqual(stat.S_IMODE(self.receipt_path.stat().st_mode), 0o600)
        self.assertEqual(stat.S_IMODE(self.receipt_path.parent.stat().st_mode), 0o700)
        self.assertEqual(list(self.receipt_path.parent.iterdir()), [self.receipt_path])

    def test_fake_release_platforms_and_index_match_the_installer_source(self):
        source = (ROOT / "src/HVO.SkyMonitor.Deployment.Cli/SiloImagePin.cs").read_text(encoding="utf-8")
        self.assertIn(f'Repository = "{SILO_REPO}";', source)
        self.assertIn(f'IndexDigest = "{SILO_INDEX}";', source)
        matches = re.findall(
            r'new\("(linux/(?:amd64|arm64))", "(?:amd64|arm64)",\s*'
            r'"(sha256:[0-9a-f]{64})",\s*"(sha256:[0-9a-f]{64})"\)', source,
        )
        expected = [(pin["platform"], pin["manifestDigest"], pin["configDigest"]) for pin in SILO_PLATFORMS]
        self.assertCountEqual(matches, expected)

    def test_offline_transfer_can_match_but_never_pass(self):
        expected = sha256(self.checksums.read_bytes())
        result = self.invoke("--offline-checksums-only", "--expect-checksums-sha256", expected,
                             "--output", str(self.receipt_path), code=2, verdict="blocked", with_evidence=False)
        self.assertIs(result["attestationsVerified"], False)
        self.assertIs(result["checksumsVerified"], True)
        self.assertEqual(result["checksumsSha256"], expected)
        self.assertEqual(json.loads(self.receipt_path.read_bytes()), result)
        self.assertEqual(self.gh_requests(), [])

    def test_offline_rejects_another_transfers_checksums(self):
        result = self.reject("--offline-checksums-only", "--expect-checksums-sha256", "1" * 64)
        self.assertIn("SHA256SUMS SHA-256", result["error"])
        self.assertIs(result["attestationsVerified"], False)
        self.assertIs(result["checksumsVerified"], False)
        self.assertEqual(self.gh_requests(), [])

    def test_explicit_attestation_modes_cannot_be_combined_with_offline(self):
        for flag in ("--verify-attestations", "--require-attestations"):
            with self.subTest(flag=flag):
                self.reject(flag, "--offline-checksums-only")
        self.assertEqual(self.gh_requests(), [])

    def test_explicit_attestation_requirement_fails_closed_without_gh(self):
        receipt = self.reject("--require-attestations", "--gh-bin", "./missing gh")
        self.assertIn("gh binary", receipt["error"])
        self.assertIs(receipt["attestationsVerified"], False)

    def test_checksums_rejects_malformed_content(self):
        original = self.checksums.read_bytes()
        cases = {
            "empty": b"",
            "missing LF": original[:-1],
            "CRLF": original.replace(b"\n", b"\r\n"),
            "NUL": original.replace(b"  ", b"\x00 ", 1),
            "duplicate": original + original.split(b"\n", 1)[0] + b"\n",
            "self listing": original + b"a" * 64 + b"  SHA256SUMS\n",
            "uppercase": b"A" + original[1:],
            "single separator": original.replace(b"  ", b" ", 1),
            "path traversal": original + b"a" * 64 + b"  ../other\n",
            "overlong": original + b"a" * 64 + b"  " + b"b" * 202 + b"\n",
            "malformed": original + b"no hash here\n",
        }
        for name, content in cases.items():
            with self.subTest(name=name):
                self.checksums.write_bytes(content)
                self.assertIn("SHA256SUMS", self.reject()["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_checksums_must_exist(self):
        self.checksums.unlink()
        self.assertIn("SHA256SUMS", self.reject()["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_maximum_asset_name_and_multi_chunk_asset_verify(self):
        asset = "a" + "z" * 200
        data = b"archive chunk" * 100_000
        (self.release_dir / asset).write_bytes(data)
        self.assets[asset] = data
        self.write_checksums()
        result = self.invoke("--verify-attestations")
        self.assertEqual(result["assetChecksums"][asset], sha256(data))

    def test_checksums_and_contents_have_an_exact_bijection(self):
        for name in ("unlisted", ".hidden"):
            with self.subTest(name=name):
                path = self.release_dir / name
                path.touch()
                self.assertIn("unlisted", self.reject()["error"])
                path.unlink()
        path = self.release_dir / ".directory"
        path.mkdir()
        self.reject()
        path.rmdir()
        self.checksums.write_bytes(self.checksums.read_bytes() + b"a" * 64 + b"  missing\n")
        self.assertIn("missing", self.reject()["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_missing_required_assets_are_rejected_even_if_not_listed(self):
        for name in ("release.json", "hvo-sky-install-linux-x64", "hvo-sky-install-linux-arm64"):
            with self.subTest(name=name):
                path = self.release_dir / name
                data = self.assets.pop(name)
                path.unlink()
                self.write_checksums()
                self.assertIn(name, self.reject()["error"])
                path.write_bytes(data)
                self.assets[name] = data
                self.write_checksums()
        self.assertEqual(self.gh_requests(), [])

    def test_corrupt_asset_replaces_a_prior_receipt_with_a_failure(self):
        self.receipt_path.parent.mkdir(mode=0o700)
        self.receipt_path.write_text('{"verdict":"pass"}\n', encoding="utf-8")
        (self.release_dir / "hvo-sky-install-linux-arm64").write_bytes(b"changed")
        result = self.reject("--output", str(self.receipt_path))
        self.assertIn("SHA-256 mismatch", result["error"])
        self.assertEqual(json.loads(self.receipt_path.read_bytes()), result)
        self.assertEqual(stat.S_IMODE(self.receipt_path.stat().st_mode), 0o600)
        self.assertEqual(self.gh_requests(), [])

    def test_missing_non_directory_and_symlinked_release_directory(self):
        bad_path = self.root / "not a directory"
        alias = self.root / "release symlink"
        alias.symlink_to(self.release_dir, target_is_directory=True)
        bad_path.touch()
        self.assertIn("--release-dir", self.reject("--release-dir", "")["error"])
        for path in (self.root / "missing", bad_path, alias):
            with self.subTest(path=path.name):
                self.assertIn("--release-dir", self.reject("--release-dir", f"{path}/")["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_symlinked_checksums_asset_hidden_entries_and_directories(self):
        for name in ("SHA256SUMS", "hvo-sky-install-linux-x64"):
            with self.subTest(name=name):
                path = self.release_dir / name
                target = self.root / name
                path.rename(target)
                path.symlink_to(target)
                self.assertIn("non-symlink", self.reject()["error"])
                path.unlink()
                target.rename(path)
        for name, target in ((".dangling", self.root / "missing"), (".link-dir", self.root)):
            with self.subTest(name=name):
                path = self.release_dir / name
                path.symlink_to(target)
                self.assertIn("non-symlink", self.reject()["error"])
                path.unlink()
        self.assertEqual(self.gh_requests(), [])

    def test_special_file_is_rejected_without_opening_it(self):
        os.mkfifo(self.release_dir / "fifo")
        self.assertIn("regular", self.reject()["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_manifest_identity_is_strict(self):
        cases = [
            (("commit",), "c" * 40), (("tag",), "v0.10.0-beta.2"), (("version",), "0.10.0-beta.2"),
            (("prerelease",), 1), (("prerelease",), False),
            (("images", "silo", "repository"), "docker.io/example/silo"),
            (("images", "silo", "digest"), "sha256:" + "1" * 64),
            (("images", "cameraAgent", "repository"), "ghcr.io/example/skymonitor-cameraagent"),
            (("images", "cameraAgent", "digest"), "sha256:" + "A" * 64),
            (("images", "cameraAgent", "digest"), CAMERA_DIGEST + "\n"),
            (("stateContracts", "cameraAgent"), []), (("stateContracts", "cameraAgent"), {}),
            (("stateContracts", "cameraAgent"), {"stateContract": "wrong-contract"}),
            (("stateContracts", "cameraAgent"), {STATE_LABEL: "wrong-contract"}),
        ]
        for keys, invalid in cases:
            with self.subTest(path=keys, invalid=invalid):
                owner = self.manifest
                for key in keys[:-1]:
                    owner = owner[key]
                original = owner[keys[-1]]
                owner[keys[-1]] = invalid
                self.write_manifest()
                self.assertIn("release.json", self.reject()["error"])
                owner[keys[-1]] = original
        self.manifest["stateContracts"].pop("cameraAgent")
        self.write_manifest()
        self.assertIn("stateContracts.cameraAgent", self.reject()["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_manifest_rejects_ambiguous_or_non_json_content_at_any_depth(self):
        valid = json.dumps(self.manifest)
        invalid = [
            '{"duplicate": 1, "duplicate": 2, ' + valid[1:],
            valid.replace('"writes": 1', '"writes": 2, "writ\\u0065s": 1'),
            "[]", '"text"', valid + "{}",
        ]
        invalid.extend(f'{{"unexpected": {number}, ' + valid[1:] for number in ("NaN", "Infinity", "-Infinity", "1e9999"))
        for content in invalid:
            with self.subTest(content=content[:70]):
                self.write_manifest(content)
                self.assertIn("release.json", self.reject()["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_supplied_approved_commit_and_transfer_digest_have_exact_syntax(self):
        for commit in ("A" * 40, "a" * 39, COMMIT + "\n", "z" * 40):
            with self.subTest(commit=commit):
                self.assertIn("--release-commit", self.reject("--release-commit", commit)["error"])
        self.assertIn("--expect-checksums-sha256", self.reject("--expect-checksums-sha256", "A" * 64)["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_silo_platform_manifest_and_config_pins_are_checked_when_present(self):
        silo = self.manifest["images"]["silo"]
        invalid_lists = [None, [], [SILO_PLATFORMS[0]], [SILO_PLATFORMS[0], SILO_PLATFORMS[0]]]
        for field in ("platform", "manifestDigest", "configDigest"):
            invalid_lists.append([SILO_PLATFORMS[0], {**SILO_PLATFORMS[1], field: "wrong"}])
        for entries in invalid_lists:
            with self.subTest(platforms=entries):
                silo["platforms"] = entries
                self.write_manifest()
                self.assertIn("images.silo.platforms", self.reject()["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_installed_observations_require_manifest_platform_pins(self):
        self.manifest["images"]["silo"].pop("platforms")
        self.write_manifest()
        for args in (("--platform", "amd64"),
                     ("--platform", "amd64", "--installed-silo-digest", SILO_PLATFORMS[0]["manifestDigest"]),
                     ("--installed-cameraagent-label", STATE_CONTRACT)):
            with self.subTest(args=args):
                self.assertIn("images.silo.platforms", self.reject(*args)["error"])
        self.assertEqual(self.gh_requests(), [])
        self.invoke()

    def test_manifest_digest_and_classic_store_config_digest_identify_the_installed_platform(self):
        for architecture, pin, field in (("amd64", SILO_PLATFORMS[0], "manifestDigest"),
                                         ("arm64", SILO_PLATFORMS[1], "configDigest")):
            with self.subTest(architecture=architecture):
                self.invoke("--platform", architecture, "--installed-silo-digest", pin[field],
                            "--installed-cameraagent-label", STATE_CONTRACT)
        self.invoke("--require-attestations", "--platform", "amd64",
                    "--installed-silo-digest", SILO_PLATFORMS[0]["manifestDigest"],
                    "--installed-silo-digest", SILO_PLATFORMS[0]["configDigest"])

    def test_wrong_platform_digest_index_only_and_invalid_label_are_rejected(self):
        for given in (SILO_INDEX, SILO_PLATFORMS[1]["manifestDigest"], SILO_PLATFORMS[1]["configDigest"], ""):
            with self.subTest(digest=given):
                result = self.reject("--platform", "amd64", "--installed-silo-digest", given)
                self.assertIn("--installed-silo-digest", result["error"])
        self.assertIn("--platform", self.reject("--installed-silo-digest", SILO_PLATFORMS[0]["manifestDigest"])["error"])
        self.assertIn(STATE_LABEL, self.reject("--installed-cameraagent-label", "cameraagent-lifecycle-v1")["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_selected_beta_tags_get_attested_receipts(self):
        for number, option in ((3, "--release-tag"), (4, "--release-version"), (12, "--release")):
            tag = f"v0.10.0-beta.{number}"
            with self.subTest(tag=tag, option=option):
                self.manifest.update(tag=tag, version=tag[1:])
                self.write_manifest()
                self.gh_log.unlink(missing_ok=True)
                self.reject()
                self.reject("--tag", tag, "--version", TAG[1:])
                self.assertEqual(self.gh_requests(), [])
                selection = tag[1:] if option == "--release-version" else tag
                receipt = self.invoke(option, selection)
                self.assertEqual(receipt["release"]["tag"], tag)
                self.assertIs(receipt["release"]["provenanceVerified"], True)
                self.assertEqual(receipt["release"]["checksumsSha256"], sha256(self.checksums.read_bytes()))
                tag_ref = f"refs/tags/{tag}"
                self.assertTrue(self.gh_requests())
                for request in self.gh_requests():
                    self.assertIn(tag_ref, request["args"])
                    self.assertIn(f"https://github.com/{wave4_release_verifier.REPOSITORY}/.github/workflows/release.yml@{tag_ref}",
                                  request["args"])

    def test_invalid_or_conflicting_release_selectors_never_attest(self):
        for tag in ("v0.10.0-beta.0", "v0.10.0-beta.04", "v0.10.0-beta.4\n", "v0.10.0",
                    "v0.10.0-rc.4", "v0.11.0-beta.4", "0.10.0-beta.4"):
            with self.subTest(tag=tag):
                self.assertIn("--release-tag", self.reject("--release-tag", tag)["error"])
        self.assertIn("same Wave 4 release",
                      self.reject("--release-tag", TAG, "--release-tag", "v0.10.0-beta.4")["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_pass_requires_real_evidence_references_with_schema_safe_values(self):
        self.assertIn("--owner-release-cut-ref", self.reject(with_evidence=False)["error"])
        missing_path = self.reject("--owner-release-cut-ref", OWNER_CUT, with_evidence=False)
        self.assertIn("--verification-evidence", missing_path["error"])
        for reference in ("", " \t", "line\nbreak", "control\x7f"):
            with self.subTest(owner_reference=reference):
                self.assertIn("--owner-release-cut-ref", self.reject("--owner-release-cut-ref", reference)["error"])
        for reference in ("/absolute.json", "../outside.json", "bad/../path.json", "a" * 513):
            with self.subTest(evidence_path=reference):
                self.assertIn("--verification-evidence", self.reject("--verification-evidence", reference)["error"])
        self.assertEqual(self.gh_requests(), [])

    def test_output_paths_cannot_enter_release_dir_through_dotdot(self):
        sibling = self.root / "sibling"
        sibling.mkdir()
        for path in (self.release_dir / "output.json", self.release_dir / "new" / "output.json",
                     sibling / ".." / self.release_dir.name / "output.json", self.release_dir / ".."):
            with self.subTest(path=path):
                self.assertIn("--output", self.reject("--output", str(path))["error"])
        self.assertEqual(set(os.listdir(self.release_dir)), self.assets.keys() | {"SHA256SUMS"})
        self.assertEqual(self.gh_requests(), [])

    def test_output_can_leave_release_dir_through_dotdot(self):
        output = self.release_dir / ".." / EVIDENCE
        self.invoke("--output", str(output))
        self.assertTrue(self.receipt_path.is_file())

    def test_output_cannot_use_a_case_alias_of_release_dir(self):
        alias = self.release_dir.with_name(self.release_dir.name.upper())
        if not alias.exists():
            self.skipTest("requires a case-insensitive filesystem")
        self.assertTrue(alias.samefile(self.release_dir))
        self.assertIn("--output", self.reject("--output", str(alias / "output.json"))["error"])
        self.assertFalse((self.release_dir / "output.json").exists())
        self.assertEqual(self.gh_requests(), [])

    def test_output_refuses_symlink_parents_even_when_dotdot_would_hide_them(self):
        alias = self.root / "alias"
        alias.symlink_to(self.release_dir, target_is_directory=True)
        for path in (alias / "output.json", alias / ".." / EVIDENCE):
            with self.subTest(path=path):
                self.assertIn("--output", self.reject("--output", str(path))["error"])
        self.assertFalse(self.receipt_path.exists())
        self.assertFalse((self.release_dir / "output.json").exists())
        self.assertEqual(self.gh_requests(), [])

    def test_output_refuses_a_symlink_even_when_the_target_is_missing(self):
        self.receipt_path.parent.mkdir(mode=0o700)
        target = self.root / "missing.json"
        self.receipt_path.symlink_to(target)
        self.assertIn("--output", self.reject("--output", str(self.receipt_path))["error"])
        self.assertTrue(self.receipt_path.is_symlink())
        self.assertFalse(target.exists())
        self.assertEqual(self.gh_requests(), [])

    def test_output_refuses_an_existing_non_private_parent(self):
        self.receipt_path.parent.mkdir()
        self.receipt_path.parent.chmod(0o755)
        self.assertIn("0700", self.reject("--output", str(self.receipt_path))["error"])
        self.assertFalse(self.receipt_path.exists())
        self.assertEqual(self.gh_requests(), [])

    def test_receipt_symlink_created_during_attestation_is_refused(self):
        result = self.reject("--output", str(self.receipt_path),
                             gh_environment={"WAVE4_TEST_RECEIPT_SYMLINK": str(self.receipt_path)})
        self.assertIn("non-symlink", result["error"])
        self.assertTrue(self.receipt_path.is_symlink())
        self.assertFalse((self.root / "absent.json").exists())

    def test_output_publication_failure_preserves_original_and_removes_temp_file(self):
        self.receipt_path.parent.mkdir(mode=0o700)
        original = b"prior receipt\n"
        self.receipt_path.write_bytes(original)
        stdout = io.StringIO()
        with contextlib.chdir(self.root), contextlib.redirect_stdout(stdout), patch.object(
                wave4_release_verifier.os, "replace", side_effect=PermissionError("synthetic atomic replace failure")):
            code = wave4_release_verifier.main(self.arguments("--output", str(self.receipt_path)))
        self.assertEqual(code, 1)
        receipt = json.loads(stdout.getvalue())
        self.assertEqual(receipt["verdict"], "fail")
        self.assertNotIn("release", receipt)
        self.assertIn("synthetic atomic replace failure", receipt["error"])
        self.assertEqual(self.receipt_path.read_bytes(), original)
        self.assertEqual(list(self.receipt_path.parent.iterdir()), [self.receipt_path])

    def test_gh_failure_on_checksums_asset_or_oci_stops_at_that_subject(self):
        subjects = ("./SHA256SUMS", "./hvo-sky-install-linux-x64", f"oci://{CAMERA_REPO}@{CAMERA_DIGEST}")
        for subject in subjects:
            with self.subTest(subject=subject):
                self.gh_log.unlink(missing_ok=True)
                receipt = self.reject(gh_environment={"WAVE4_TEST_GH_FAIL": subject})
                self.assertIs(receipt["attestationsVerified"], False)
                self.assertIn(subject, receipt["error"])
                self.assertEqual(self.gh_requests()[-1]["args"][2], subject)
                self.assertEqual(receipt["attestations"][-1]["exitCode"], 23)
                self.assertIn("synthetic provenance rejection", receipt["attestations"][-1]["stderr"])

    def test_gh_timeout_fails_without_checking_other_subjects(self):
        receipt = self.reject("--attestation-timeout", "0.5", gh_environment={"WAVE4_TEST_GH_TIMEOUT": "./SHA256SUMS"})
        self.assertIs(receipt["attestationsVerified"], False)
        self.assertIn("timed out", receipt["error"])
        self.assertEqual(len(self.gh_requests()), 1)

    def test_interrupted_attestation_publishes_a_failure_receipt(self):
        stdout = io.StringIO()
        with contextlib.chdir(self.root), contextlib.redirect_stdout(stdout), patch.object(
                wave4_release_verifier.subprocess, "run", side_effect=KeyboardInterrupt):
            code = wave4_release_verifier.main(self.arguments("--output", str(self.receipt_path)))
        self.assertEqual(code, 1)
        result = json.loads(stdout.getvalue())
        self.assertEqual(result["verdict"], "fail")
        self.assertEqual(result["error"], "Verification interrupted")
        self.assertIs(result["attestationsVerified"], False)
        self.assertNotIn("release", result)
        self.assertEqual(json.loads(self.receipt_path.read_bytes()), result)

    def test_release_content_changing_during_attestation_is_rejected(self):
        receipt = self.reject(gh_environment={"WAVE4_TEST_GH_MUTATE": "./hvo-sky-install-linux-x64"})
        self.assertIs(receipt["attestationsVerified"], False)
        self.assertIn("changed during verification", receipt["error"])


if __name__ == "__main__":
    unittest.main()
