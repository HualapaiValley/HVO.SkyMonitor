"""Run #2499 negative controls on in-memory copies. No builds or timing."""
import argparse
from collections import Counter
from copy import deepcopy
import json
from pathlib import Path
import sys

sys.dont_write_bytecode = True
from summarize import difference, identity
from validate import frozen_key, require, validate


def duplicate_prior(run):
    # Replace all four events of the second prior with the first. The aggregate
    # stage, operation and byte counts still match, as does the contributor list.
    sample = run["samples"][0]
    first, second = [s["ChecksumSha256"] for s in sample["sources"][:2]]
    events = sample["probe"]["Transfers"]

    def counts():
        return Counter((e["Stage"], e["Operation"], e["Bytes"]) for e in events)

    original = counts()
    replaced = 0
    for event in events:
        if event["Stage"] == "frozen" and event["Sha256"] == second:
            event["Sha256"] = first
            replaced += 1
    require(first != second and replaced == 4 and original == counts(), "Invalid mutation")


def check(directory, legacy):
    revision = json.loads((directory / "environment.json").read_bytes())["revisions"]["base"]
    raw, history = "W1-raw-5", "W1-sparse-10000"
    runs = {key: json.loads((directory / f"{key}-1-base.json").read_bytes()) for key in (raw, history)}
    for key, run in runs.items():
        validate(run, key, revision, "base", 1, legacy)

    def reject(key, name, reason, change):
        data = deepcopy(runs[key])
        change(data)
        try:
            validate(data, key, revision, "base", 1, legacy)
        except ValueError as error:
            require(reason in str(error), f"Wrong rejection for {name}: {error}")
            print(f"rejected {name} ({reason})")
            return
        raise ValueError(f"Accepted {name}")

    reject(raw, "duplicated prior with unchanged totals", "Payload sequence", duplicate_prior)
    reject(raw, "wrong event size", "Payload sequence",
           lambda r: r["samples"][0]["probe"]["Transfers"][0].update(Bytes=1))
    reject(raw, "duplicate index", "Missing or reordered sample", lambda r: r["samples"][1].update(index=5))
    reject(raw, "reordered prior", "Bad frozen order", lambda r: r["samples"][0]["sources"].insert(
        0, r["samples"][0]["sources"].pop(1)))
    reject(raw, "missing primary time", "Timing keys",
           lambda r: r["samples"][0]["probe"]["Milliseconds"].pop(frozen_key(r["samples"][0]["primary"])))
    reject(history, "missing select", "Timing keys", lambda r: r["samples"][0]["probe"]["Milliseconds"].pop("select"))
    reject(history, "missing retry", "Timing keys", lambda r: r["retry"]["Milliseconds"].pop("binding"))
    reject(history, "wrong materialization", "Wrong query counts",
           lambda r: r["samples"][0]["probe"].update(Materialized=511))
    if not legacy:
        reject(raw, "wrong trial", "Wrong arm or trial", lambda r: r.update(trial=2))
        reject(raw, "missing warmup", "Missing occupancy", lambda r: r["ownership"].pop(0))
        reject(raw, "lost version", "Retained full-size", lambda r: r["ownership"][-1]["retained"].pop())
        reject(history, "dirty precondition", "Dirty WAL",
               lambda r: r["checkpoints"][5]["before"].update(Frames=1))
        reject(history, "timed backfill", "Unexpected WAL backfill",
               lambda r: r["checkpoints"][5]["after"].update(Backfilled=1))
        reject(history, "wrong WAL length", "Inconsistent WAL length",
               lambda r: r["checkpoints"][5]["after"].update(Bytes=1))

    modified = deepcopy(runs[raw])
    modified["samples"][5]["product"]["manifestSha256"] = "0" * 64
    require(identity(modified) != identity(runs[raw]), "Changed product evidence went undetected")
    require(difference(dict(ms=2, gen2=1), dict(ms=1, gen2=3)) == dict(ms=-1, gen2=2), "Wrong pair sign")
    print("detected evidence drift and checked signed other-minus-base differences")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--legacy", action="store_true")
    args = parser.parse_args()
    check(args.directory, args.legacy)
