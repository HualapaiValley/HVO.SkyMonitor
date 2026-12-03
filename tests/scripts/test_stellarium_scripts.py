import json
import os
from pathlib import Path
import select
import shlex
import shutil
import signal
import subprocess
import tempfile
import unittest


SOURCE_SCRIPTS = Path(__file__).resolve().parents[2] / "scripts"
SETUP = "setup:stellarium"
VALIDATE = "validate:stellarium"
CONTAINER = "validate:stellarium-container"
PIN = "23.4-2build3"
DEFAULT_IMAGE = "hvo-stellarium-validation:24.4-noble"
PACKAGES = [
    "stellarium=23.4-2build3",
    "stellarium-data=23.4-2build3",
    "xvfb=2:21.1.12-1ubuntu1.6",
    "xauth=1:1.1.2-1build1",
    "libgl1-mesa-dri=25.2.8-0ubuntu0.24.04.2",
    "imagemagick=8:6.9.12.98+dfsg1-5.2build2",
    "jq=1.7.1-3ubuntu0.24.04.2",
    "fonts-dejavu-core=2.37-8",
    "fontconfig=2.15.0-1.1ubuntu2",
]
STATUS_PACKAGES = [package.split("=")[0] for package in PACKAGES[:7]]
SIGNALS = (signal.SIGINT, signal.SIGTERM, signal.SIGHUP)
SCREEN = ["-a", "-s", "-screen 0 1024x1024x24 -nolisten tcp"]
LIMIT = ["--signal=TERM", "--kill-after=10s", "45s"]
MANIFEST_FILTER = """
    .schemaVersion == 1 and
    .stellarium.packageVersion == "23.4-2build3" and
    .stellarium.runtimeVersion == "Stellarium 24.4" and
    .stellarium.viewportWidth == 1024 and
    .stellarium.viewportHeight == 1024 and
    .sensor.imageCircleRadiusPixels == (0.98 * ([.sensor.width, .sensor.height] | min) / 2) and
    (.landmarks | length) == 5 and
    (.stars | length) > 0
"""
REPORT_FILTER = "length == 1 and .[0].passed == true"

# Bash functions keep the stubs fast. The renderer uses a separate process
# when the test needs to deliver a signal while Bash waits for it.
STUB = r'''#!/bin/bash
run_stub() {
    local tool="$1" default_report command_name
    shift
    printf '%s\0' "$tool" "$#" "$@" >> "$CALLS"

    case "$tool" in
        sudo) "$@" ;;
        apt-get)
            [[ "$DEBIAN_FRONTEND" == noninteractive ]] || return 98
            if [[ "$1" == install ]]; then return "${INSTALL_STATUS:-0}"; fi
            ;;
        apt-cache)
            if [[ "$2" == "${POLICY_PACKAGE:-}" ]]; then
                printf '%s\n' "${POLICY_TEXT:-}"
                return "${POLICY_STATUS:-0}"
            fi
            printf '%s:\n  Installed: (none)\n  Candidate: 23.4-2build3\n  Version table:\n     23.4-2build3 500\n        500 noble/universe\n' "$2"
            ;;
        dpkg-query)
            case "$2" in
                '-f=${Status}')
                    if [[ "$3" == "${MISSING_PACKAGE:-}" ]]; then return 1; fi
                    printf 'install ok installed'
                    ;;
                '-f=${Version}')
                    if [[ "$3" == "${VERSION_PACKAGE:-}" ]]; then
                        printf '%s' "${PACKAGE_VERSION:-}"
                        return "${VERSION_STATUS:-0}"
                    fi
                    printf '23.4-2build3'
                    ;;
                '-f=${Package}\t${Version}\n')
                    printf 'stellarium-data\t23.4-2build3\nstellarium\t23.4-2build3\n'
                    ;;
                *) return 98 ;;
            esac
            ;;
        docker)
            case "$1" in
                build)
                    if [[ -n "${SWAP_RESULTS:-}" ]]; then
                        rmdir "$SWAP_RESULTS"
                        ln -s "$OUTSIDE" "$SWAP_RESULTS"
                    fi
                    return "${BUILD_STATUS:-0}"
                    ;;
                run) return "${RUN_STATUS:-0}" ;;
                *) return 98 ;;
            esac
            ;;
        sha256sum)
            case "$1" in
                */d3-celestial-v0.7.32-topology.tsv) printf 'topology-checksum  %s\n' "$1" ;;
                */SIMBAD_ENDPOINTS.md) printf 'endpoint-checksum  %s\n' "$1" ;;
                *) return 98 ;;
            esac
            ;;
        xvfb-run|timeout)
            if [[ "$tool" == xvfb-run ]]; then
                [[ "$TZ:$LIBGL_ALWAYS_SOFTWARE:$GALLIUM_DRIVER:$QT_SCALE_FACTOR:$LC_ALL" == UTC:1:llvmpipe:1:C.UTF-8 ]] || return 98
            fi
            shift 3
            if [[ -n "${READY_FD:-}" ]]; then exec "$@"; fi
            command_name="${1##*/}"
            shift
            run_stub "$command_name" "$@"
            ;;
        stellarium)
            if [[ "$1" == --version ]]; then
                printf '%s\n' "${RUNTIME_VERSION-Stellarium 24.4}"
                return "${PROBE_STATUS:-0}"
            fi
            [[ "$1" == --user-dir && "$3" == --startup-script && "$5" == --screenshot-dir ]] || return 98
            if [[ -n "${READY_FD:-}" ]]; then
                printf 'ready\n' >&"$READY_FD"
                IFS= read -r -u "$RESUME_FD"
            fi
            printf 'console output\n'
            printf 'user log\n' > "$2/log.txt"
            if [[ "${WRITE_RECORD:-1}" == 1 ]]; then
                printf '%s\n' "${COORDINATES-COMPLETE}" > "$2/stellarium-output.txt"
            fi
            if [[ "${WRITE_PNG:-1}" == 1 ]]; then
                printf 'diagnostic PNG\n' > "$6/hualapai-fisheye.png"
            fi
            return "${STELLARIUM_STATUS:-0}"
            ;;
        jq)
            # test:stellarium runs the real jq parser and validator against fixtures.
            case "$1:$2" in
                '-r:.constellationValidation.embeddedTopologySha256') printf '%s\n' "${TOPOLOGY_HASH:-topology-checksum}" ;;
                '-r:.constellationValidation.endpointCoordinateSource.artifactSha256') printf '%s\n' "${ENDPOINT_HASH:-endpoint-checksum}" ;;
                '-Rn:-f') printf '{"fixture":"coordinates"}\n'; return "${PARSER_STATUS:-0}" ;;
                '-n:--arg') printf '{"runtimeVersion":"%s","packageVersion":"%s","dataPackageVersion":"%s"}\n' "$4" "$7" "${10}" ;;
                '-n:--slurpfile')
                    default_report='{"passed":true}'
                    printf '%s' "${REPORT-$default_report}"
                    return "${VALIDATOR_STATUS:-0}"
                    ;;
                '-es:length == 1 and .[0].passed == true')
                    [[ "$(<"$3")" == '{"passed":true}' ]]
                    ;;
                '-e:.passed')
                    case "$(<"$3")" in
                        '{"passed":true}'|'{"passed":"true"}'|'{"passed":1}'|'{"passed":[]}'|*' {"passed":true}') return 0 ;;
                        *) return 1 ;;
                    esac
                    ;;
                "-e:$MANIFEST_FILTER") return "${MANIFEST_STATUS:-0}" ;;
                *) return 98 ;;
            esac
            ;;
        convert) return 98 ;;
        *) return 98 ;;
    esac
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    set -eu
    run_stub "${0##*/}" "$@"
else
    apt-cache() { run_stub apt-cache "$@"; }
    apt-get() { run_stub apt-get "$@"; }
    dpkg-query() { run_stub dpkg-query "$@"; }
    jq() { run_stub jq "$@"; }
    sha256sum() { run_stub sha256sum "$@"; }
    if [[ -x "$PATH/docker" ]]; then docker() { run_stub docker "$@"; }; fi
    if [[ -x "$PATH/sudo" ]]; then sudo() { run_stub sudo "$@"; }; fi
    if [[ -z "${READY_FD:-}" ]]; then xvfb-run() { run_stub xvfb-run "$@"; }; fi
fi
'''


def restore_signals():
    for signum in SIGNALS:
        signal.signal(signum, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, SIGNALS)


class ScriptTestCase(unittest.TestCase):
    def setUp(self):
        tmpdir = tempfile.mkdtemp(prefix="stellarium-contract-")
        self.root = Path(tmpdir).resolve()
        self.addCleanup(shutil.rmtree, self.root)
        self.repo = self.root / "checkout with spaces"
        self.scripts = self.repo / "scripts"
        self.bin = self.root / "bin"
        self.runtime_tmp = self.root / "user dirs"
        self.home = self.root / "home"
        self.log = self.root / "calls"
        self.results = self.repo / "TestResults" / "stellarium"
        self.outside = self.root / "outside"
        self.run_dir = self.results / "contract-run"
        for directory in (self.scripts, self.bin, self.runtime_tmp, self.outside):
            directory.mkdir(parents=True)

        # Use the runner's Bash and keep the scripts' PATH closed for missing-tool tests.
        for command in ("bash", "awk", "cp", "cut", "date", "dirname", "grep", "id", "ln",
                        "mkdir", "mktemp", "rm", "rmdir", "sort", "tail"):
            target = shutil.which(command, path=None if command == "bash" else os.defpath)
            self.assertIsNotNone(target, command)
            (self.bin / command).symlink_to(target)
        stub = self.root / "stub"
        stub.write_text(STUB, encoding="utf-8")
        stub.chmod(0o755)
        for command in ("convert", "docker", "stellarium", "sudo", "timeout", "xvfb-run"):
            (self.bin / command).symlink_to(stub)

        self.env = {
            "PATH": str(self.bin),
            "HOME": str(self.home),
            "TMPDIR": str(self.runtime_tmp),
            "LC_ALL": "C",
            "BASH_ENV": str(stub),
            "CALLS": str(self.log),
            "MANIFEST_FILTER": MANIFEST_FILTER,
            "OUTSIDE": str(self.outside),
            "STELLARIUM_RUN_ID": self.run_dir.name,
            "TEST_EUID": "501",
        }

    def copy_script(self, name, replacements=()):
        source = (SOURCE_SCRIPTS / name).read_text(encoding="utf-8")
        # Substitute machine-specific operands in the disposable copy only.
        for original, replacement in replacements:
            self.assertEqual(source.count(original), 1, original)
            source = source.replace(original, replacement)
        script = self.scripts / name
        script.write_text(source, encoding="utf-8")
        script.chmod(0o755)

    def run_script(self, name, *args, relative=False, cwd=None, **env):
        cwd = self.root if cwd is None else cwd
        script = self.scripts / name
        if relative:
            script = script.relative_to(cwd)
        return subprocess.run(
            [str(self.bin / "bash"), str(script), *args], cwd=cwd, env={**self.env, **env}, stdin=subprocess.DEVNULL,
            capture_output=True, text=True, timeout=3, preexec_fn=restore_signals,
        )

    def assert_status(self, run, status, message=None):
        self.assertEqual(run.returncode, status, f"{run.stdout}\n{run.stderr}")
        if message is not None:
            self.assertIn(message, run.stderr)

    def calls(self, command=None):
        if not self.log.exists():
            return []
        fields = self.log.read_bytes().decode("utf-8").split("\0")[:-1]
        calls = []
        offset = 0
        while offset < len(fields):
            name, count = fields[offset:offset + 2]
            end = offset + 2 + int(count)
            args = fields[offset + 2:end]
            if command is None:
                calls.append((name, args))
            elif name == command:
                calls.append(args)
            offset = end
        return calls

    def cdpath_decoy(self):
        decoy = self.root / "decoy"
        (decoy / self.scripts.relative_to(self.root)).mkdir(parents=True)
        return str(decoy)


class SetupTests(ScriptTestCase):
    def setUp(self):
        super().setUp()
        self.release = self.root / "os release"
        self.release.write_text('ID=ubuntu\nVERSION_ID="24.04"\n', encoding="utf-8")
        fixture = shlex.quote(str(self.release))
        self.copy_script(SETUP, (
            ("-r /etc/os-release", f"-r {fixture}"),
            ("source /etc/os-release", f"source {fixture}"),
            ("$EUID", "$TEST_EUID"),
        ))

    def test_rejects_arguments_before_installing(self):
        for argument in ("--help", "extra"):
            with self.subTest(argument=argument):
                self.assert_status(self.run_script(SETUP, argument), 2, "Usage:")
        self.assertEqual(self.calls(), [])

    def test_requires_os_release(self):
        self.release.unlink()
        self.assert_status(self.run_script(SETUP), 1, "/etc/os-release is unavailable")
        self.assertEqual(self.calls(), [])

    def test_requires_ubuntu_24_04_from_the_file(self):
        for release in ('ID=debian\nVERSION_ID="24.04"', 'ID=ubuntu\nVERSION_ID="22.04"',
                        'VERSION_ID="24.04"', 'ID=ubuntu'):
            with self.subTest(release=release):
                self.release.write_text(release + "\n", encoding="utf-8")
                self.assert_status(self.run_script(SETUP, ID="ubuntu", VERSION_ID="24.04"),
                                   1, "requires Ubuntu 24.04")
                self.assertEqual(self.calls(), [])

    def test_refuses_non_root_without_sudo(self):
        (self.bin / "sudo").unlink()
        self.assert_status(self.run_script(SETUP), 1, "requires root or sudo")
        self.assertEqual(self.calls(), [])

    def test_installs_exact_pins_with_sudo_and_checks_both_versions(self):
        run = self.run_script(SETUP)
        self.assert_status(run, 0)
        install = ["install", "-y", "--no-install-recommends", *PACKAGES]
        self.assertEqual(self.calls(), [
            ("sudo", ["apt-get", "update"]),
            ("apt-get", ["update"]),
            ("apt-cache", ["policy", "stellarium"]),
            ("apt-cache", ["policy", "stellarium-data"]),
            ("sudo", ["apt-get", *install]),
            ("apt-get", install),
            ("dpkg-query", ["-W", "-f=${Version}", "stellarium"]),
            ("dpkg-query", ["-W", "-f=${Version}", "stellarium-data"]),
        ])
        self.assertIn("Stellarium 24.4", run.stdout)

    def test_root_skips_sudo_and_accepts_the_installed_policy_row(self):
        (self.bin / "sudo").unlink()
        self.assert_status(self.run_script(
            SETUP, TEST_EUID="0", POLICY_PACKAGE="stellarium",
            POLICY_TEXT="stellarium:\n  Version table:\n *** 23.4-2build3 500\n",
        ), 0)
        self.assertEqual(self.calls("sudo"), [])
        self.assertEqual(self.calls("apt-get"), [["update"], ["install", "-y", "--no-install-recommends", *PACKAGES]])

    def test_rejects_similar_policy_version(self):
        for package in ("stellarium", "stellarium-data"):
            with self.subTest(package=package):
                self.log.unlink(missing_ok=True)
                self.assert_status(self.run_script(
                    SETUP, POLICY_PACKAGE=package,
                    POLICY_TEXT=f"{package}:\n  Candidate: {PIN}0\n  Version table:\n     {PIN}0 500\n",
                ), 1, f"Pinned package {package}={PIN} is unavailable")
                self.assertEqual(self.calls("apt-get"), [["update"]])

    def test_policy_command_error_blocks_install_even_with_matching_output(self):
        self.assert_status(self.run_script(
            SETUP, POLICY_PACKAGE="stellarium-data", POLICY_TEXT=f"     {PIN} 500\n", POLICY_STATUS="17",
        ), 1, "is unavailable")
        self.assertEqual(self.calls("apt-get"), [["update"]])

    def test_install_failure_skips_post_install_verification(self):
        self.assert_status(self.run_script(SETUP, INSTALL_STATUS="17"), 17)
        self.assertEqual(self.calls("dpkg-query"), [])

    def test_post_install_version_mismatch_fails(self):
        run = self.run_script(SETUP, VERSION_PACKAGE="stellarium-data", PACKAGE_VERSION="23.4-2build30")
        self.assert_status(run, 1, "Expected stellarium-data=23.4-2build3")
        self.assertNotIn("packages are installed", run.stdout)

    def test_post_install_query_error_fails(self):
        run = self.run_script(SETUP, VERSION_PACKAGE="stellarium", PACKAGE_VERSION=PIN, VERSION_STATUS="17")
        self.assert_status(run, 17)
        self.assertNotIn("packages are installed", run.stdout)


class ContainerTests(ScriptTestCase):
    def setUp(self):
        super().setUp()
        self.copy_script(CONTAINER)

    def expected_docker_calls(self, image):
        return [
            ["build", "--platform", "linux/amd64", "--file", str(self.repo / "docker/stellarium/Dockerfile"),
             "--tag", image, str(self.repo)],
            ["run", "--rm", "--platform", "linux/amd64", "--network", "none", "--read-only",
             "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--user", f"{os.getuid()}:{os.getgid()}",
             "--tmpfs", "/tmp:rw,nosuid,nodev,noexec,size=512m", "--mount",
             f"type=bind,source={self.results},target=/results", image],
        ]

    def test_exact_docker_invocations_with_decoy_cdpath(self):
        self.assert_status(self.run_script(CONTAINER, relative=True, CDPATH=self.cdpath_decoy()), 0)
        self.assertEqual(self.calls("docker"), self.expected_docker_calls(DEFAULT_IMAGE))
        self.assertTrue(self.results.is_dir())

    def test_accepts_custom_registry_image_and_propagates_run_status(self):
        for registry in ("registry.example:5000", "[2001:db8::1]:5000"):
            with self.subTest(registry=registry):
                self.log.unlink(missing_ok=True)
                image = f"{registry}/hvo/stellarium:custom-tag"
                self.assert_status(self.run_script(CONTAINER, STELLARIUM_IMAGE=image, RUN_STATUS="17"), 17)
                self.assertEqual(self.calls("docker"), self.expected_docker_calls(image))

    def test_rejects_unexpected_arguments(self):
        for argument in ("--network", "extra"):
            with self.subTest(argument=argument):
                self.assert_status(self.run_script(CONTAINER, argument), 2, "Usage:")
        self.assertEqual(self.calls(), [])
        self.assertFalse(self.results.exists())

    def test_rejects_unsafe_or_empty_images(self):
        for image in ("", "--privileged", "white space", "tag\n", "bad;tag"):
            with self.subTest(image=image):
                self.assert_status(self.run_script(CONTAINER, STELLARIUM_IMAGE=image), 2, "STELLARIUM_IMAGE")
        self.assertEqual(self.calls(), [])
        self.assertFalse(self.results.exists())

    def test_missing_docker_exits_two_without_creating_results(self):
        (self.bin / "docker").unlink()
        self.assert_status(self.run_script(CONTAINER), 2, "Docker is required")
        self.assertFalse(self.results.exists())

    def test_mkdir_failure_exits_two_before_docker(self):
        for path in (self.results.parent, self.results):
            with self.subTest(path=path.name):
                path.parent.mkdir(exist_ok=True)
                path.touch()
                try:
                    self.assert_status(self.run_script(CONTAINER), 2)
                    self.assertEqual(self.calls("docker"), [])
                finally:
                    path.unlink()

    def test_refuses_symlinked_output_paths(self):
        for path in (self.results.parent, self.results):
            with self.subTest(path=path.name):
                path.parent.mkdir(exist_ok=True)
                path.symlink_to(self.outside, target_is_directory=True)
                try:
                    self.assert_status(self.run_script(CONTAINER), 2, "symlink")
                    self.assertEqual(self.calls(), [])
                    self.assertEqual(list(self.outside.iterdir()), [])
                finally:
                    path.unlink()

    def test_rechecks_mount_after_build(self):
        self.assert_status(self.run_script(CONTAINER, SWAP_RESULTS=str(self.results)), 2, "symlink")
        self.assertEqual(self.calls("docker"), self.expected_docker_calls(DEFAULT_IMAGE)[:1])

    def test_build_failure_skips_run(self):
        self.assert_status(self.run_script(CONTAINER, BUILD_STATUS="17"), 17)
        self.assertEqual(self.calls("docker"), self.expected_docker_calls(DEFAULT_IMAGE)[:1])


class ValidatorTests(ScriptTestCase):
    def setUp(self):
        super().setUp()
        self.stellarium = str(self.bin / "stellarium")
        self.copy_script(VALIDATE, (('"/usr/bin/stellarium"', shlex.quote(self.stellarium)),))
        self.fixtures = self.repo / "tests/fixtures/stellarium"
        self.manifest = str(self.fixtures / "hualapai-fisheye-v1.json")
        self.ssc = str(self.scripts / "stellarium/hualapai-fisheye.ssc")

    def assert_clean_user_dir(self):
        self.assertEqual(list(self.runtime_tmp.iterdir()), [])

    def test_successful_run_retains_diagnostics_and_uses_exact_arguments(self):
        run = self.run_script(VALIDATE, relative=True, CDPATH=self.cdpath_decoy())
        self.assert_status(run, 0)
        self.assertIn(f"Stellarium validation passed: {self.run_dir / 'report.json'}", run.stdout)
        self.assertEqual(self.calls("dpkg-query"), [
            *[["-W", "-f=${Status}", package] for package in STATUS_PACKAGES],
            ["-W", "-f=${Version}", "stellarium"],
            ["-W", "-f=${Version}", "stellarium-data"],
            ["-W", "-f=${Package}\\t${Version}\\n"],
        ])
        launches = self.calls("stellarium")
        self.assertEqual(len(launches), 2)
        user_dir = launches[1][1]
        self.assertEqual(Path(user_dir).parent, self.runtime_tmp)
        workload = ["--user-dir", user_dir, "--startup-script", self.ssc, "--screenshot-dir", str(self.run_dir),
                    "--full-screen", "yes", "--dump-opengl-details"]
        self.assertEqual(launches, [["--version"], workload])
        self.assertEqual(self.calls("xvfb-run"), [
            [*SCREEN, self.stellarium, "--version"],
            [*SCREEN, "timeout", *LIMIT, self.stellarium, *workload],
        ])
        self.assertEqual(self.calls("timeout"), [[*LIMIT, self.stellarium, *workload]])
        self.assertEqual(self.calls("convert"), [])
        self.assertEqual(self.calls("sha256sum"), [
            [str(self.repo / "src/HVO.SkyMonitor.Astronomy/Data/d3-celestial-v0.7.32-topology.tsv")],
            [str(self.fixtures / "SIMBAD_ENDPOINTS.md")],
        ])
        jq = self.calls("jq")
        self.assertEqual(len(jq), 7)
        self.assertEqual(jq[:3], [
            ["-e", MANIFEST_FILTER, self.manifest],
            ["-r", ".constellationValidation.embeddedTopologySha256", self.manifest],
            ["-r", ".constellationValidation.endpointCoordinateSource.artifactSha256", self.manifest],
        ])
        self.assertEqual(jq[3][:-1], [
            "-n", "--arg", "runtimeVersion", "Stellarium 24.4", "--arg", "packageVersion", PIN,
            "--arg", "dataPackageVersion", PIN, "--arg", "manifest", self.manifest, "--arg", "startupScript", self.ssc,
        ])
        self.assertEqual(jq[4:], [
            ["-Rn", "-f", str(self.fixtures / "parse-output.jq"), str(self.run_dir / "stellarium-output.txt")],
            ["-n", "--slurpfile", "m", self.manifest, "--slurpfile", "a", str(self.run_dir / "actual.json"),
             "-f", str(self.fixtures / "validate.jq")],
            ["-es", REPORT_FILTER, str(self.run_dir / "report.json")],
        ])
        self.assertEqual(set(path.name for path in self.run_dir.iterdir()), {
            "actual.json", "console.log", "hualapai-fisheye.png", "packages.txt", "report.json",
            "settings.json", "settings.txt", "stellarium-output.txt", "stellarium.log",
        })
        self.assertEqual(json.loads((self.run_dir / "report.json").read_text()), {"passed": True})
        self.assertEqual((self.run_dir / "console.log").read_text(), "console output\n")
        self.assertEqual((self.run_dir / "stellarium.log").read_text(), "user log\n")
        self.assertIn(f"stellarium_data_package_version={PIN}", (self.run_dir / "settings.txt").read_text())
        self.assert_clean_user_dir()

    def test_rejects_unexpected_arguments(self):
        for argument in ("--help", "extra"):
            with self.subTest(argument=argument):
                self.assert_status(self.run_script(VALIDATE, argument), 2, "Usage:")
        self.assertEqual(self.calls(), [])
        self.assertFalse(self.results.exists())

    def test_rejects_run_ids_that_escape_the_results_directory(self):
        for run_id in (".", "..", "../escaped"):
            with self.subTest(run_id=run_id):
                self.assert_status(self.run_script(VALIDATE, STELLARIUM_RUN_ID=run_id), 2, "STELLARIUM_RUN_ID")
        self.assertEqual(self.calls(), [])
        self.assertFalse(self.results.parent.exists())

    def test_results_override_can_be_relative_and_contain_spaces(self):
        override = "-custom results/..cache"
        run = self.run_script(VALIDATE, STELLARIUM_RESULTS_ROOT=override, STELLARIUM_RUN_ID="run with spaces")
        self.assert_status(run, 0)
        self.assertTrue((self.root / override / "run with spaces" / "report.json").is_file())
        self.assertFalse(self.results.exists())
        self.assert_clean_user_dir()

    def test_rejects_parent_segments_in_results_root(self):
        (self.repo / "link").symlink_to(self.outside, target_is_directory=True)
        for root in ("missing/../link", f"{self.repo}/missing/../link/sub", "..", "../outside", "scripts/.."):
            with self.subTest(root=root):
                run = self.run_script(VALIDATE, cwd=self.repo, STELLARIUM_RESULTS_ROOT=root)
                self.assert_status(run, 2, "STELLARIUM_RESULTS_ROOT")
                self.assertEqual(list(self.outside.iterdir()), [])
                self.assertFalse((self.repo / "missing").exists())
        self.assertEqual(self.calls(), [])

    def test_rejects_linked_results_ancestors_and_dangling_results(self):
        self.results.parent.symlink_to(self.outside, target_is_directory=True)
        self.assert_status(self.run_script(VALIDATE), 2, "symlink")
        self.results.parent.unlink()
        self.results.parent.mkdir()
        self.results.symlink_to(self.outside / "missing", target_is_directory=True)
        self.assert_status(self.run_script(VALIDATE, STELLARIUM_RESULTS_ROOT=f"{self.results}/"), 2, "symlink")
        self.assertEqual(list(self.outside.iterdir()), [])
        self.assertEqual(self.calls(), [])
        self.assert_clean_user_dir()

    def test_rejects_a_preexisting_run_instead_of_reusing_its_artifacts(self):
        self.run_dir.mkdir(parents=True)
        png = self.run_dir / "hualapai-fisheye.png"
        report = self.run_dir / "report.json"
        png.write_text("stale PNG", encoding="utf-8")
        report.write_text("stale report", encoding="utf-8")
        self.assert_status(self.run_script(VALIDATE, WRITE_PNG="0"), 2, "run directory")
        self.assertEqual(png.read_text(), "stale PNG")
        self.assertEqual(report.read_text(), "stale report")
        self.assertEqual(self.calls("xvfb-run"), [])
        self.assert_clean_user_dir()

    def test_rejects_symlinked_run_directory(self):
        self.results.mkdir(parents=True)
        self.run_dir.symlink_to(self.outside, target_is_directory=True)
        self.assert_status(self.run_script(VALIDATE), 2, "run directory")
        self.assertEqual(list(self.outside.iterdir()), [])
        self.assertEqual(self.calls("xvfb-run"), [])
        self.assert_clean_user_dir()

    def test_does_not_leak_user_dir_if_output_setup_fails(self):
        self.home.write_text("not a directory", encoding="utf-8")
        self.assert_status(self.run_script(VALIDATE), 2)
        self.assert_clean_user_dir()
        self.assertEqual(self.calls("xvfb-run"), [])

    def test_missing_package_exits_two(self):
        self.assert_status(self.run_script(VALIDATE, MISSING_PACKAGE="xvfb"), 2, "Missing Stellarium validation packages: xvfb")
        self.assertEqual(self.calls("xvfb-run"), [])

    def test_wrong_package_version_exits_two(self):
        self.assert_status(self.run_script(VALIDATE, VERSION_PACKAGE="stellarium", PACKAGE_VERSION="other"),
                           2, "Incorrect pinned package versions: stellarium=other")
        self.assertEqual(self.calls("xvfb-run"), [])

    def test_failed_version_query_cannot_supply_a_matching_pin(self):
        self.assert_status(self.run_script(VALIDATE, VERSION_PACKAGE="stellarium-data", PACKAGE_VERSION=PIN, VERSION_STATUS="17"),
                           2, "Incorrect pinned package versions:")
        self.assertEqual(self.calls("xvfb-run"), [])

    def test_missing_convert_and_stellarium_exits_two(self):
        (self.bin / "convert").unlink()
        self.assert_status(self.run_script(VALIDATE), 2, "required command 'convert'")
        (self.bin / "convert").symlink_to(self.root / "stub")
        (self.bin / "stellarium").unlink()
        self.assert_status(self.run_script(VALIDATE), 2, "Pinned Stellarium executable is unavailable")
        self.assertEqual(self.calls("xvfb-run"), [])

    def test_bad_manifest_or_checksum_prevents_launch(self):
        for env, status, message in (
            ({"MANIFEST_STATUS": "1"}, 1, None),
            ({"TOPOLOGY_HASH": "changed"}, 2, "topology checksum mismatch"),
            ({"ENDPOINT_HASH": "changed"}, 2, "endpoint source checksum mismatch"),
        ):
            with self.subTest(env=env):
                self.assert_status(self.run_script(VALIDATE, **env), status, message)
        self.assertEqual(self.calls("xvfb-run"), [])
        self.assertFalse(self.results.exists())
        self.assert_clean_user_dir()

    def test_runtime_probe_failures_exit_two_and_remove_user_dir(self):
        for version, status in (("Stellarium 24.40", "0"), ("Stellarium 24.4-beta", "0"),
                                ("unrecognized output", "0"), ("Stellarium 24.4", "17")):
            with self.subTest(version=version, status=status):
                self.assert_status(self.run_script(VALIDATE, STELLARIUM_RUN_ID=f"probe-{version}-{status}",
                                                   RUNTIME_VERSION=version, PROBE_STATUS=status),
                                   2, "Incorrect Stellarium executable version")
                self.assert_clean_user_dir()
        self.assertEqual(self.calls("timeout"), [])

    def test_run_failure_maps_to_one_and_retains_diagnostics(self):
        for status in (17, 124, 137):
            with self.subTest(status=status):
                run_dir = self.results / f"run-{status}"
                run = self.run_script(VALIDATE, STELLARIUM_RUN_ID=run_dir.name, STELLARIUM_STATUS=str(status))
                message = f"exited with status {status}" if status == 17 else "timed out after 45 seconds"
                self.assert_status(run, 1, message)
                for name in ("console.log", "stellarium.log", "stellarium-output.txt"):
                    self.assertTrue((run_dir / name).is_file(), name)
                self.assertFalse((run_dir / "report.json").exists())
                self.assert_clean_user_dir()

    def test_incomplete_record_or_missing_png_blocks_report(self):
        for index, (env, message) in enumerate((
            ({"WRITE_RECORD": "0"}, "complete coordinate record"),
            ({"COORDINATES": "INCOMPLETE"}, "complete coordinate record"),
            ({"WRITE_PNG": "0"}, "diagnostic PNG"),
        )):
            with self.subTest(env=env):
                run_dir = self.results / f"missing-{index}"
                self.assert_status(self.run_script(VALIDATE, STELLARIUM_RUN_ID=run_dir.name, **env), 1, message)
                self.assertFalse((run_dir / "actual.json").exists())
                self.assertFalse((run_dir / "report.json").exists())
                self.assert_clean_user_dir()

    def test_parser_or_validator_error_cannot_report_success(self):
        for stage in ("PARSER_STATUS", "VALIDATOR_STATUS"):
            with self.subTest(stage=stage):
                run = self.run_script(VALIDATE, STELLARIUM_RUN_ID=stage, **{stage: "17"})
                self.assert_status(run, 17)
                self.assertNotIn("Stellarium validation passed", run.stdout)
                self.assert_clean_user_dir()

    def test_requires_one_report_with_a_boolean_true_passed(self):
        for index, report in enumerate((
            '{"passed":false}', '{}', '{"passed":null}', '{"passed":"true"}', '{"passed":1}',
            '{"passed":[]}', '', 'malformed', '{"passed":false} {"passed":true}',
        )):
            with self.subTest(report=report):
                run_dir = self.results / f"report-{index}"
                run = self.run_script(VALIDATE, STELLARIUM_RUN_ID=run_dir.name, REPORT=report)
                self.assert_status(run, 1, "coordinate validation failed")
                self.assertNotIn("Stellarium validation passed", run.stdout)
                self.assertEqual((run_dir / "report.json").read_text(), report)
                self.assert_clean_user_dir()

    def test_signals_clean_user_dir_and_stop_validation(self):
        for signum in SIGNALS:
            with self.subTest(signum=signum.name):
                ready_read, ready_write = os.pipe()
                resume_read, resume_write = os.pipe()
                self.addCleanup(os.close, ready_read)
                self.addCleanup(os.close, resume_write)
                run_dir = self.results / signum.name
                command = [str(self.scripts / VALIDATE)]
                env = {**self.env, "STELLARIUM_RUN_ID": run_dir.name,
                       "READY_FD": str(ready_write), "RESUME_FD": str(resume_read)}
                try:
                    process = subprocess.Popen(command, cwd=self.root, env=env, start_new_session=True,
                                               preexec_fn=restore_signals, pass_fds=(ready_write, resume_read),
                                               stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                               stderr=subprocess.PIPE, text=True)
                finally:
                    os.close(ready_write)
                    os.close(resume_read)
                with process:
                    try:
                        self.assertEqual(select.select([ready_read], [], [], 2)[0], [ready_read])
                        self.assertEqual(os.read(ready_read, 16), b"ready\n")
                        self.assertEqual(len(list(self.runtime_tmp.iterdir())), 1)
                        if signum == signal.SIGINT:
                            # An interrupt sent only to Bash still cancels a successful renderer.
                            process.send_signal(signum)
                            os.write(resume_write, b"resume\n")
                        else:
                            os.killpg(process.pid, signum)
                        stdout, stderr = process.communicate(timeout=2)
                        self.assertIn(process.returncode, (-signum, 128 + signum), stderr)
                        self.assertNotIn("Stellarium validation passed", stdout)
                    finally:
                        if process.poll() is None:
                            os.killpg(process.pid, signal.SIGKILL)
                self.assertFalse((run_dir / "report.json").exists())
                self.assert_clean_user_dir()
