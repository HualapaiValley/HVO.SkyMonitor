#!/usr/bin/env python3
"""Offline contracts for terminal screenshots and the local Compose wrappers."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET

REPOSITORY = Path(__file__).resolve().parents[2]
DOCS_SCRIPT = "scripts/docs:terminal-screenshots"
CONVERTER = "tests/cli/ansi-to-svg.py"
LOGS_SCRIPT = "scripts/infra:logs"
STATUS_SCRIPT = "scripts/infra:status"
PROJECTS = (
    "tests/HVO.SkyMonitor.Deployment.Cli.Tests/HVO.SkyMonitor.Deployment.Cli.Tests.csproj",
    "tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj",
)
ANSI = "\x1b[1;31mscreen <&>\x1b[0m\n"
OLD_SVG = b"<svg>previous screenshots</svg>\n"
SVG = "{http://www.w3.org/2000/svg}"

DOCKER = """
import json
import os
import sys

print(json.dumps({"cwd": os.getcwd(), "args": sys.argv[1:], "pid": os.getpid()}))
sys.exit(int(os.environ["DOCKER_EXIT"]))
"""

DOTNET = r"""
import json
import os
from pathlib import Path
import sys

work = Path(os.environ["HVO_TERMINAL_RENDERS_DIR"])
with open(os.environ["DOTNET_LOG"], "a", encoding="utf-8") as log:
    print(json.dumps([sys.argv[1:], str(work), os.environ["DOCKER_HOST"]]), file=log)
for name in json.loads(os.environ["RENDER_NAMES"]):
    work.joinpath(f"{name}.ans").write_text("\x1b[1;31mscreen <&>\x1b[0m\n", encoding="utf-8")
if os.environ.get("SVG_ONLY"):
    work.joinpath("unrelated.svg").write_text("<svg/>", encoding="utf-8")
if os.environ.get("STAGING_COLLISION"):
    stage = Path(os.environ["TERMINAL_TARGET"] + f".staging.{os.getppid()}")
    stage.mkdir(exist_ok=True)
    stage.joinpath("keep").touch()
sys.exit(int(os.environ["DOTNET_EXIT"]))
"""

CP_WITH_BACKUP_COLLISION = """
import os
from pathlib import Path
import sys

target = Path(os.environ["TERMINAL_TARGET"])
stage = Path(sys.argv[-1])
if ".staging." not in stage.name:
    stage = stage.parent
backup = target.with_name(f"{target.name}.old.{stage.suffix[1:]}")
backup.mkdir()
backup.joinpath("keep").touch()
os.execv("/bin/cp", ["cp", *sys.argv[1:]])
"""

MV = """
import json
import os
from pathlib import Path
import signal
import subprocess
import sys

source, destination = map(Path, sys.argv[-2:])
action = os.environ["MOVE_ACTION"]
if action == "fail-promotion" and any(".staging." in part for part in source.parts):
    sys.exit(23)
subprocess.run(["/bin/mv", *sys.argv[1:]], check=True)
if ".old." in destination.name:
    if action in ("interrupt", "terminate"):
        os.kill(os.getppid(), signal.SIGINT if action == "interrupt" else signal.SIGTERM)
    if action == "run-contender":
        result = subprocess.run(
            [os.environ["DOCS_SCRIPT"]], text=True, capture_output=True, timeout=10,
            env=dict(os.environ, MOVE_ACTION="", RENDER_NAMES='["ui-contender"]'),
        )
        Path(os.environ["CONTENDER_LOG"]).write_text(
            json.dumps([result.returncode, result.stderr]), encoding="utf-8",
        )
"""


class ScriptTests(unittest.TestCase):
    def setUp(self):
        workspace = tempfile.TemporaryDirectory(prefix="hvo-script-")
        self.addCleanup(workspace.cleanup)
        self.workspace = Path(workspace.name).resolve()
        self.checkout = self.workspace / "-checkout with spaces"
        self.caller = self.workspace / "caller"
        self.tools = self.workspace / "bin"
        self.scratch = self.workspace / "scratch"
        for directory in (self.caller, self.tools, self.scratch):
            directory.mkdir()
        for name in (DOCS_SCRIPT, CONVERTER, LOGS_SCRIPT, STATUS_SCRIPT):
            destination = self.checkout / name
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(REPOSITORY / name, destination)
        self.target = self.checkout / "docs" / "images" / "terminal"
        self.target.mkdir(parents=True)
        self.target.joinpath("old.svg").write_bytes(OLD_SVG)
        self.dotnet_log = self.workspace / "dotnet.jsonl"
        self.contender_log = self.workspace / "contender.json"
        self.env = dict(
            os.environ,
            PATH=os.pathsep.join((str(self.tools), os.environ["PATH"])),
            CDPATH="",
            TMPDIR=str(self.scratch),
            DOCS_SCRIPT=str(self.checkout / DOCS_SCRIPT),
            TERMINAL_TARGET=str(self.target),
            DOTNET_LOG=str(self.dotnet_log),
            CONTENDER_LOG=str(self.contender_log),
            DOCKER_EXIT="0",
            DOTNET_EXIT="0",
            RENDER_NAMES="[]",
            MOVE_ACTION="",
            SVG_ONLY="",
            STAGING_COLLISION="",
        )
        self.write_tool("docker", DOCKER)
        self.write_tool("dotnet", DOTNET)

    def write_tool(self, name, program):
        tool = self.tools / name
        tool.write_text("#!/usr/bin/env python3\n" + program, encoding="utf-8")
        tool.chmod(0o700)

    def run_script(self, script, *args, cwd=None, relative=False, **env):
        cwd = cwd or self.caller
        executable = self.checkout / script
        if relative:
            executable = executable.relative_to(cwd)
        command = [str(executable), *args]
        if str(executable).startswith("-"):
            command = ["bash", "--", *command]
        return subprocess.run(
            command, cwd=cwd, env=dict(self.env, **env),
            capture_output=True, text=True, timeout=20,
        )

    def cdpath_decoy(self):
        decoy = self.workspace / "decoy"
        (decoy / "scripts").mkdir(parents=True)
        return str(decoy)

    def assert_svg(self, path, title, text="screen <&>"):
        root = ET.parse(path).getroot()
        self.assertEqual(root.tag, SVG + "svg")
        self.assertEqual(root.attrib["aria-label"], title)
        self.assertIn(text, [node.text for node in root.iter(SVG + "text")])

    def assert_previous_screens(self):
        self.assertEqual(sorted(path.name for path in self.target.iterdir()), ["old.svg"])
        self.assertEqual(self.target.joinpath("old.svg").read_bytes(), OLD_SVG)

    def assert_render_cleanup(self, *siblings):
        self.assertEqual(list(self.scratch.iterdir()), [])
        self.assertEqual(
            sorted(path.name for path in self.target.parent.iterdir()),
            sorted(("terminal", *siblings)),
        )


class TerminalScreenshotsTests(ScriptTests):
    def test_ci_draws_in_place_with_expected_titles_and_preserves_ansi(self):
        folder = self.caller / "terminal-renders"
        folder.mkdir()
        titles = {"install-step": "hvo-sky-install", "ui-status": "hvo-sky ui",
                  "custom [a] <&>": "custom [a] <&>"}
        for name in titles:
            folder.joinpath(f"{name}.ans").write_text(ANSI, encoding="utf-8")
        result = self.run_script(DOCS_SCRIPT, "--draw", str(folder))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Drew 3 terminal screens", result.stdout)
        for name, title in titles.items():
            self.assert_svg(folder / f"{name}.svg", title)
            self.assertEqual(folder.joinpath(f"{name}.ans").read_text(encoding="utf-8"), ANSI)
        self.assertFalse(self.dotnet_log.exists())
        self.assert_previous_screens()

    def test_ci_accepts_empty_render_directory(self):
        folder = self.caller / "terminal-renders"
        folder.mkdir()
        result = self.run_script(DOCS_SCRIPT, "--draw", str(folder))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Drew 0 terminal screens", result.stdout)
        self.assertEqual(list(folder.iterdir()), [])
        self.assertFalse(self.dotnet_log.exists())
        self.assert_previous_screens()

    def test_draw_accepts_flag_like_folder_and_screen_names(self):
        for dirname in ("renders", "-renders"):
            with self.subTest(dirname=dirname):
                folder = self.caller / dirname
                folder.mkdir()
                folder.joinpath("install-step.ans").write_text(ANSI, encoding="utf-8")
                folder.joinpath("-odd.ans").write_text(ANSI, encoding="utf-8")
                result = self.run_script(DOCS_SCRIPT, "--draw", dirname)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assert_svg(folder / "-odd.svg", "-odd")
                self.assert_svg(folder / "install-step.svg", "hvo-sky-install")

    def test_draw_rejects_bad_argument_lists(self):
        for args in (("--draw",), ("--draw", ""), ("--draw", ".", "extra"), ("--other", ".")):
            with self.subTest(args=args):
                result = self.run_script(DOCS_SCRIPT, *args)
                self.assertEqual(result.returncode, 2, result.stderr)
                self.assertIn("Usage:", result.stderr)
        self.assertFalse(self.dotnet_log.exists())

    def test_draw_refuses_missing_file_or_symlink_directory(self):
        folder = self.caller / "renders"
        folder.mkdir()
        folder.joinpath("ui-status.ans").write_text(ANSI, encoding="utf-8")
        self.caller.joinpath("file").touch()
        self.caller.joinpath("link").symlink_to(folder, target_is_directory=True)
        self.caller.joinpath("dangling").symlink_to(self.caller / "missing", target_is_directory=True)
        for name in ("missing", "file", "link", "link///", "link/./", "dangling"):
            with self.subTest(name=name):
                folder.joinpath("ui-status.svg").unlink(missing_ok=True)
                result = self.run_script(DOCS_SCRIPT, "--draw", name)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertFalse(folder.joinpath("ui-status.svg").exists())
        self.assertFalse(self.dotnet_log.exists())

    def test_draw_refuses_symlinked_input(self):
        screen = self.caller / "screen.ans"
        outside = self.workspace / "outside"
        outside.write_text(ANSI, encoding="utf-8")
        screen.symlink_to(outside)
        result = self.run_script(DOCS_SCRIPT, "--draw", ".")
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertFalse(self.caller.joinpath("screen.svg").exists())

    def test_draw_refuses_symlinked_output(self):
        outside = self.workspace / "outside"
        outside.write_text(ANSI, encoding="utf-8")
        self.caller.joinpath("screen.ans").write_text(ANSI, encoding="utf-8")
        self.caller.joinpath("screen.svg").symlink_to(outside)
        result = self.run_script(DOCS_SCRIPT, "--draw", ".")
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertEqual(outside.read_text(encoding="utf-8"), ANSI)

    def test_draw_replaces_svg_without_overwriting_a_hard_link(self):
        outside = self.workspace / "outside.svg"
        outside.write_bytes(OLD_SVG)
        self.caller.joinpath("screen.ans").write_text(ANSI, encoding="utf-8")
        output = self.caller / "screen.svg"
        os.link(outside, output)
        result = self.run_script(DOCS_SCRIPT, "--draw", ".")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_svg(output, "screen")
        self.assertEqual(outside.read_bytes(), OLD_SVG)

    def test_draw_writes_valid_xml_for_invalid_terminal_text_and_title(self):
        name = "custom\x01"
        self.caller.joinpath(f"{name}.ans").write_text("screen\ufffe shot\n", encoding="utf-8")
        result = self.run_script(DOCS_SCRIPT, "--draw", ".")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_svg(self.caller / f"{name}.svg", "custom\ufffd", "screen shot")

    def test_draw_discovers_relative_checkout_with_cdpath_set(self):
        self.caller.joinpath("screen.ans").write_text(ANSI, encoding="utf-8")
        result = self.run_script(
            DOCS_SCRIPT, "--draw", str(self.caller), cwd=self.checkout, relative=True,
            CDPATH=self.cdpath_decoy(),
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_svg(self.caller / "screen.svg", "screen")

    def test_draw_discovers_flag_like_checkout_path(self):
        self.caller.joinpath("screen.ans").write_text(ANSI, encoding="utf-8")
        result = self.run_script(DOCS_SCRIPT, "--draw", str(self.caller), cwd=self.workspace, relative=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_svg(self.caller / "screen.svg", "screen")

    def test_full_render_runs_both_projects_and_publishes_only_rendered_screens(self):
        result = self.run_script(DOCS_SCRIPT, RENDER_NAMES='["install-step", "ui-status"]', SVG_ONLY="1")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(sorted(path.name for path in self.target.iterdir()), ["install-step.svg", "ui-status.svg"])
        for name, title in (("install-step", "hvo-sky-install"), ("ui-status", "hvo-sky ui")):
            self.assert_svg(self.target / f"{name}.svg", title)
        calls = [json.loads(line) for line in self.dotnet_log.read_text(encoding="utf-8").splitlines()]
        self.assertEqual([args for args, _, _ in calls], [
            ["test", str(self.checkout / project), "--configuration", "Release", "--filter",
             "TestCategory=Unit&TestCategory!=Performance&FullyQualifiedName~RenderTests"]
            for project in PROJECTS
        ])
        self.assertEqual(len({work for _, work, _ in calls}), 1)
        for _, work, docker_host in calls:
            self.assertEqual(Path(work).parent, self.scratch)
            self.assertFalse(Path(work).exists())
            self.assertEqual(docker_host, "unix:///tmp/hvo-no-docker.sock")
        self.assert_render_cleanup()

    def test_full_render_uses_tmpdir_and_cleans_it_on_failure(self):
        result = self.run_script(DOCS_SCRIPT, RENDER_NAMES='["install-step"]', DOTNET_EXIT="18")
        self.assertEqual(result.returncode, 18, result.stderr)
        [call] = self.dotnet_log.read_text(encoding="utf-8").splitlines()
        _, work, _ = json.loads(call)
        self.assertEqual(Path(work).parent, self.scratch)
        self.assertFalse(Path(work).exists())
        self.assert_previous_screens()
        self.assert_render_cleanup()

    def test_full_render_can_create_the_screenshot_directory(self):
        shutil.rmtree(self.target.parent)
        result = self.run_script(DOCS_SCRIPT, RENDER_NAMES='["install-step"]')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_svg(self.target / "install-step.svg", "hvo-sky-install")
        self.assert_render_cleanup()

    def test_full_render_requires_at_least_one_ansi_screen(self):
        for svg_only in ("", "1"):
            with self.subTest(svg_only=svg_only):
                result = self.run_script(DOCS_SCRIPT, SVG_ONLY=svg_only)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn("saved no screens", result.stderr)
                self.assert_previous_screens()
                self.assert_render_cleanup()

    def test_full_render_preserves_screens_on_promotion_failure(self):
        self.write_tool("mv", MV)
        result = self.run_script(DOCS_SCRIPT, RENDER_NAMES='["install-step"]', MOVE_ACTION="fail-promotion")
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assert_previous_screens()
        self.assert_render_cleanup()

    def test_full_render_refuses_linked_destination_or_parent(self):
        outside = self.workspace / "outside"
        for directory in (self.target, self.target.parent):
            with self.subTest(directory=directory):
                directory.rename(outside)
                directory.symlink_to(outside, target_is_directory=True)
                try:
                    result = self.run_script(DOCS_SCRIPT, RENDER_NAMES='["install-step"]')
                    self.assertEqual(result.returncode, 1, result.stderr)
                    self.assertTrue(directory.is_symlink())
                    self.assert_previous_screens()
                    self.assert_render_cleanup()
                finally:
                    if directory.is_symlink():
                        directory.unlink()
                    else:
                        shutil.rmtree(directory)
                    outside.rename(directory)

    def test_full_render_preserves_unowned_staging_directory(self):
        result = self.run_script(DOCS_SCRIPT, RENDER_NAMES='["install-step"]', STAGING_COLLISION="1")
        unowned = list(self.target.parent.glob("terminal.staging.*"))
        self.assertEqual(len(unowned), 1, result.stderr)
        self.assertTrue(unowned[0].joinpath("keep").is_file())
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_svg(self.target / "install-step.svg", "hvo-sky-install")
        self.assert_render_cleanup(unowned[0].name)

    def test_full_render_does_not_overwrite_existing_backup_directory(self):
        self.write_tool("cp", CP_WITH_BACKUP_COLLISION)
        result = self.run_script(DOCS_SCRIPT, RENDER_NAMES='["install-step"]')
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assert_previous_screens()
        backups = list(self.target.parent.glob("terminal.old.*"))
        self.assertEqual(len(backups), 1)
        self.assertEqual([p.name for p in backups[0].iterdir()], ["keep"])
        self.assert_render_cleanup(backups[0].name)

    def test_full_render_restores_previous_screens_on_interruption_during_swap(self):
        self.write_tool("mv", MV)
        for action, signal_number in (("terminate", 15), ("interrupt", 2)):
            with self.subTest(action=action):
                result = self.run_script(DOCS_SCRIPT, RENDER_NAMES='["install-step"]', MOVE_ACTION=action)
                self.assertIn(result.returncode, (128 + signal_number, -signal_number), result.stderr)
                self.assert_previous_screens()
                self.assert_render_cleanup()

    def test_full_render_serializes_concurrent_publication(self):
        self.write_tool("mv", MV)
        result = self.run_script(DOCS_SCRIPT, RENDER_NAMES='["install-step"]', MOVE_ACTION="run-contender")
        self.assertEqual(result.returncode, 0, result.stderr)
        contender_code, contender_error = json.loads(self.contender_log.read_text(encoding="utf-8"))
        self.assertEqual(contender_code, 1, contender_error)
        self.assertEqual([path.name for path in self.target.iterdir()], ["install-step.svg"])
        self.assert_svg(self.target / "install-step.svg", "hvo-sky-install")
        self.assert_render_cleanup()


class ComposeTests(ScriptTests):
    def assert_docker_call(self, result, args, code=0):
        self.assertEqual(result.returncode, code, result.stderr)
        call = json.loads(result.stdout)
        self.assertEqual(call["cwd"], str(self.checkout))
        self.assertEqual(call["args"], ["compose", "-f", "docker-compose.apps.yml", *args])

    def test_logs_defaults_to_follow_and_forwards_flags_and_services(self):
        for args in ((), ("--tail", "50", "cameraagent"), ("-f", "service with spaces", "$*;[]", "")):
            with self.subTest(args=args):
                self.assert_docker_call(self.run_script(LOGS_SCRIPT, *args), ["logs", "-f", *args])

    def test_status_defaults_to_cameraagent_only_with_no_arguments(self):
        for args in ((), ("--format", "json"), ("cameraagent", "other service * $")):
            with self.subTest(args=args):
                self.assert_docker_call(
                    self.run_script(STATUS_SCRIPT, *args), ["ps", *(args or ("cameraagent",))],
                )

    def test_compose_wrappers_ignore_cdpath_and_accept_flag_like_checkout_path(self):
        cdpath = self.cdpath_decoy()
        for script, args in ((LOGS_SCRIPT, ["logs", "-f"]), (STATUS_SCRIPT, ["ps", "cameraagent"])):
            for cwd in (self.checkout, self.workspace):
                with self.subTest(script=script, cwd=cwd):
                    result = self.run_script(script, cwd=cwd, relative=True, CDPATH=cdpath)
                    self.assert_docker_call(result, args)

    def test_compose_wrappers_exec_docker_and_propagate_its_exit(self):
        for script in (LOGS_SCRIPT, STATUS_SCRIPT):
            with self.subTest(script=script):
                process = subprocess.Popen(
                    [str(self.checkout / script)], cwd=self.caller,
                    env=dict(self.env, DOCKER_EXIT="41"), text=True,
                    stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                )
                with process:
                    try:
                        stdout, stderr = process.communicate(timeout=20)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.communicate()
                        raise
                self.assertEqual(process.returncode, 41, stderr)
                self.assertEqual(json.loads(stdout)["pid"], process.pid)


if __name__ == "__main__":
    unittest.main()
