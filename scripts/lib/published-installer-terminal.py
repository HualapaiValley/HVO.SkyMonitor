#!/usr/bin/env python3
"""Run a published hvo-sky-install as an operator would, on a terminal and without one (#1317).

The installer is published without Terminal.Gui's syntax highlighting: TextMateSharp, its grammars and Onigwrap's native
Oniguruma (Directory.Build.targets). This shows the single file carries none of them and still works: --help, a run
without a terminal that refuses with exit 2, and the wizard's first page on a pseudo-terminal at 80 x 24 and 120 x 32,
left with Esc (exit 130, nothing saved).

    python3 scripts/lib/published-installer-terminal.py PUBLISHED-INSTALLER

scripts/test:deployment-installer runs it on the installer it publishes.
"""

from __future__ import annotations

from pathlib import Path
import re
import runpy

# Load the sibling's probe machinery without running its CLI or writing a bytecode cache.
PROBE = runpy.run_path(str(Path(__file__).with_name("published-hvo-sky-terminal.py")))
CARRIED = ("Terminal.Gui.dll", "Wcwidth.dll")
TIMEOUT_SECONDS = 60
KEY_DELAY_SECONDS = 0.5
INSTALL = ("cameraagent", "install")


def check_installer(installer: str, environment: dict[str, str], config: str) -> None:
    result = PROBE["run_command"](installer, ("--help",), environment, TIMEOUT_SECONDS)
    if result.returncode != 0 or not re.match(r"Usage: hvo-sky-install(?:\s|\Z)", result.stdout):
        raise PROBE["ProbeError"](f"--help exited {result.returncode}: {result.stdout[:200]}{result.stderr[:200]}")
    PROBE["check_no_saves"](config)
    print("ok: --help prints the usage (exit 0)")
    PROBE["check_no_terminal"](installer, INSTALL, environment, TIMEOUT_SECONDS, "--friendly-name is required.")
    PROBE["check_no_saves"](config)
    print("ok: without a terminal nothing is asked and the missing value is named (exit 2)")
    for columns, rows in ((80, 24), (120, 32)):
        PROBE["run_terminal"](installer, INSTALL, environment, columns, rows,
                              markers=("HVO SKYMONITOR INSTALLER", "CAMERA", "STEP 1 OF"),
                              page="the wizard's first page", key=b"\x1b", key_name="Esc", expected_code=130,
                              timeout=TIMEOUT_SECONDS, key_delay=KEY_DELAY_SECONDS, closing_text="Cancelled")
        PROBE["check_no_saves"](config)
        print(f"ok: the wizard's first page shows at {columns} x {rows}, and Esc leaves it with nothing saved (exit 130)")


def main() -> None:
    PROBE["verify"]("installer", "the installer", CARRIED, check_installer)


if __name__ == "__main__":
    main()
