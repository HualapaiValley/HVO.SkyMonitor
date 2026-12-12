"""Run the #2499 comparison locally from a clean repository root."""
import argparse
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
from probes import instrument

PROJECT = "tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj"
CELLS = [f"{workload}-{kind}-{size}" for workload in ("W1", "W2")
         for kind in ("raw", "dense", "sparse")
         for size in ((1, 5) if kind == "raw" else (5, 512, 10000))]


def command(*args):
    return subprocess.check_output(args, text=True).strip()


def build(root, revision):
    root.mkdir()
    archive = root / "source.tar"
    subprocess.run(["git", "archive", "--output", archive, revision], check=True)
    subprocess.run(["tar", "-xf", archive, "-C", root], check=True)
    instrument(root)
    subprocess.run(["dotnet", "build", PROJECT, "-c", "Release", "-warnaserror",
                    f"-p:SourceRevisionId={revision}"], cwd=root, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="fresh directory for JSON samples")
    parser.add_argument("--against", help="second local Git revision for an interleaved comparison")
    parser.add_argument("--trials", type=int, default=3)
    parser.add_argument("--cells", nargs="+", choices=CELLS, default=CELLS)
    args = parser.parse_args()
    if args.trials < 1 or command("git", "status", "--porcelain"):
        parser.error("Use a clean worktree and a positive trial count.")
    revisions = {"base": command("git", "rev-parse", "HEAD")}
    if args.against:
        revisions["other"] = command("git", "rev-parse", "--verify", "--end-of-options", args.against + "^{commit}")
    output = args.output.resolve()
    output.mkdir(parents=True)
    environment = dict(revisions=revisions, command=sys.argv, trials=args.trials, cells=args.cells, host=platform.node(), system=platform.platform(),
                       cpu=command("lscpu"), memory=Path("/proc/meminfo").read_text().splitlines()[0],
                       storage=command("findmnt", "-no", "SOURCE,FSTYPE", "-T", tempfile.gettempdir()),
                       sdk=command("dotnet", "--version"), concurrency=1, configuration="Release")
    (output / "environment.json").write_text(json.dumps(environment, indent=2))
    with tempfile.TemporaryDirectory(prefix="rolling-2499-") as temporary:
        for name, revision in revisions.items():
            build(Path(temporary) / name, revision)
        for trial in range(1, args.trials + 1):
            # Reverse order to expose load, warming or drift between neighbors.
            step = 1 if trial % 2 else -1
            for cell in args.cells[::step]:
                for name in list(revisions)[::step]:
                    destination = output / f"{cell}-{trial}-{name}.json"
                    print(destination.name, os.getloadavg(), flush=True)
                    subprocess.run(["dotnet", "test", PROJECT, "-c", "Release", "--no-build", "--filter",
                                    "FullyQualifiedName~MeasureRollingPublicationAndIngress"],
                                   env=dict(os.environ, HVO_ROLLING_CELL=cell, HVO_ROLLING_REVISION=revisions[name],
                                            HVO_ROLLING_OUTPUT=str(destination)),
                                   cwd=Path(temporary) / name, check=True)
                    if not destination.exists():
                        raise RuntimeError(f"Test produced no evidence for {destination.name}")


if __name__ == "__main__":
    main()
