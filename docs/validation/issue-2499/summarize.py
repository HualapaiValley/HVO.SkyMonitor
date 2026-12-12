"""Validate and reduce independent #2499 processes, preserving trial order and identity."""
import argparse
from collections import Counter
import hashlib
import json
from math import ceil
from pathlib import Path
from statistics import mean, median
import sys

sys.dont_write_bytecode = True
from validate import frozen_key, require, validate


def encoded(data):
    return json.dumps(data, sort_keys=True, separators=(",", ":"), allow_nan=False).encode()


def sha(data):
    return hashlib.sha256(data).hexdigest()


def identity(run):
    fields = ("index", "primary", "ChecksumSha256", "sources", "product",
              "CommittedManifestSha256", "CaptureGraphRevisionId")
    return sha(encoded([run["hashes"], [[s[k] for k in fields] for s in run["samples"]]]))


def publication_rows(windows, counts):
    """Compute the exposure table from every checked trace, keeping each prior separate."""
    for window in windows:
        by_role = {}
        for row in window["payloads"]:
            role = row["stage"]
            if role == "frozen" and row["position"]:
                role = row["position"]
            if role == "mean" and "processing.hash" in row["operations"]:
                role = "publish"
            if role == "accept":
                role = "admission"
            by_role.setdefault(role, Counter()).update(row["operations"])
        for key, c in by_role.items():
            values = [c["silo.get"], sum(n for op, n in c.items() if op.endswith(".hash") and op != "fixture.hash"),
                      c["rolling.copy"], c["stage.write"] + c["spool.write"], c["fixture.put"], c["fixture.hash"],
                      c["fixture.get.copy"] + c["fixture.buffer.copy"] + c["fixture.array.copy"]]
            role = "prior" if isinstance(key, int) else key
            require(counts.setdefault(role, values) == values, "Inconsistent per-payload totals")


def stats(runs):
    samples = [s for r in runs for s in r["samples"]]
    elapsed = sorted(s["elapsedMs"] for s in samples)

    def stage(s, name):
        if name == "primaryFrozen":
            name = frozen_key(s["primary"])
        return s["probe"]["Milliseconds"][name]

    def mids(fn):
        return [median(fn(s) for s in r["samples"]) for r in runs]

    times = mids(lambda s: s["elapsedMs"])
    result = dict(ms=median(times), low=min(times), high=max(times), p95=elapsed[ceil(.95 * len(elapsed)) - 1],
                  ops=1000 / mean(elapsed), cpuMs=mean(s["cpuMs"] for s in samples),
                  cpuSeconds=sum(s["cpuMs"] for s in samples) / 1000,
                  allocated=mean(s["bytes"] for s in samples), gen2=sum(s["collections"] for s in samples),
                  rssMiB=median(s["workingSet"] for s in samples) / 2**20,
                  peakMiB=max(s["peak"] for s in samples) / 2**20,
                  initialize=median(r["startup"]["Milliseconds"]["initialize"] for r in runs))
    for key in ("lockMs", "ingressMs", "lockSamples", "flushes", "syncs"):
        result[key] = median(s[key] for s in samples)
    admission = mids(lambda s: s["ingressMs"])
    result.update(ingressLow=min(admission), ingressHigh=max(admission))
    raw = samples[0]["product"] is not None
    for key in ("acceptGate", "lifecycleGateWait", "binding", "reader", "select", "refresh"):
        result[key] = median(stage(s, key) for s in samples)
    metric = "primaryFrozen" if raw else "select"
    values = mids(lambda s: stage(s, metric))
    result.update(stageLow=min(values), stageHigh=max(values))
    if raw:
        for key in ("lane", "primaryFrozen"):
            result[key] = median(stage(s, key) for s in samples)
    else:
        for key in ("Queried", "Materialized", "ManifestBytes", "Parsed", "Selected"):
            result[key] = median(s["probe"][key] for s in samples)
        result["retryBinding"] = median(r["retry"]["Milliseconds"]["binding"] for r in runs)
        result["retryHits"] = sum(r["retry"]["KeyedHits"] for r in runs)
        result["retryChecks"] = sum(r["retry"]["RetryChecks"] for r in runs)
    result["reconciliations"] = sum(r["startup"]["Reconciliations"] for r in runs)
    if "trial" in runs[0]:
        for key in ("CallbackBytes", "CallbackMs", "Callbacks"):
            result[key] = mean(s["probe"][key] for s in samples)
        if not raw:
            states = [x for r in runs for x in r["checkpoints"]]
            restored = [x["restored"] for x in states]
            pending = [r["Frames"] - r["Backfilled"] for r in restored]
            require(len({r["pageSize"] for r in runs}) == 1, "Mixed SQLite page sizes")
            result.update(pageSize=runs[0]["pageSize"], resets=len(states), pendingMin=min(pending),
                          pendingMax=max(pending), restoresWithDebt=sum(n > 0 for n in pending),
                          preMax=max(x["before"]["Frames"] for x in states),
                          postBackfilledMax=max(x["after"]["Backfilled"] for x in states))
            for phase in ("restored", "after"):
                for key in ("Frames", "Backfilled", "Bytes"):
                    data = [x[phase][key] for x in states]
                    result[phase + key + "Min"] = min(data)
                    result[phase + key + "Max"] = max(data)
    return result


def difference(a, b):
    require(a.keys() == b.keys(), "Different metric sets")
    return {k: b[k] - a[k] for k in a}


def summarize(directory, legacy=False, partial=False, details=None):
    env = json.loads((directory / "environment.json").read_bytes())
    require(env.get("schema", 1) == (1 if legacy else 2), "Pass --legacy only for R0")
    require(env["trials"] >= (1 if partial else 3) and env["configuration"] == "Release" and env["concurrency"] == 1
            and env["sdk"] == "10.0.402", "Unexpected measurement environment")
    cells = env["cells"]
    all_cells = {f"{w}-{k}-{n}" for w in ["W1", "W2"] for k in ["raw", "dense", "sparse"]
                 for n in ([1, 5] if k == "raw" else [5, 512, 10000])}
    require(cells and len(set(cells)) == len(cells) and set(cells) <= all_cells
            and (partial or set(cells) == all_cells), "Unexpected cell matrix")
    arms = env["revisions"]
    require(list(arms) in (["base"], ["base", "other"]), "Unexpected arms")
    trials = range(1, env["trials"] + 1)
    names = [f"{cell}-{i}-{arm}.json" for i in trials
             for cell in (cells if i % 2 else cells[::-1])
             for arm in (list(arms) if i % 2 else list(arms)[::-1])]
    extras = {"environment.json"} if legacy else {"environment.json", "load.json"}
    require({f.name for f in directory.glob("*.json")} == set(names) | extras, "Missing or extra trial")
    load = None
    if not legacy:
        load = json.loads((directory / "load.json").read_bytes())
        require(list(load["processes"]) == names and 0 <= load["preflightPercent"] <= 15
                and all(0 <= n <= 100 for n in load["processes"].values()), "Wrong process order or busy host")
    if details:
        details.mkdir(parents=True)
    index = {name: sha((directory / name).read_bytes()) for name in sorted(extras)}
    metrics, paired, proofs = {}, {}, {}
    counts, digests = {}, {}
    for cell in cells:
        reference = None
        per_arm = {}
        for label, revision in arms.items():
            runs = []
            for trial in trials:
                name = f"{cell}-{trial}-{label}.json"
                data = (directory / name).read_bytes()
                index[name] = sha(data)
                run = json.loads(data)
                try:
                    windows, ownership = validate(run, cell, revision, label, trial, legacy)
                except (KeyError, TypeError, ValueError) as ex:
                    raise ValueError(f"{name}: {ex}") from ex
                if run["cell"][1] == "raw":
                    publication_rows(windows, counts)
                    digest = run["samples"][0]["product"]["ChecksumSha256"]
                    require(digests.setdefault(cell, digest) == digest, "Changed output at index 5")
                fingerprint = identity(run)
                if reference is None:
                    reference = fingerprint
                require(reference == fingerprint, f"Input, output or provenance mismatch in {name}")
                proof = dict(identity=fingerprint, payloads=sha(encoded(windows)), ownership=ownership)
                if not legacy:
                    proof["observations"] = sha(encoded(run["ownership"] or run["checkpoints"]))
                if details:
                    (details / name).write_bytes(encoded(dict(windows=windows, proof=proof,
                                                             ownership=run.get("ownership"),
                                                             checkpoints=run.get("checkpoints"))))
                proofs[name] = proof
                runs.append(run)
            per_arm[label] = [stats([r]) for r in runs]
            metrics[cell, label] = stats(runs)
        if "other" in arms:
            paired[cell] = [dict(trial=i, order="AB" if i % 2 else "BA",
                                 otherMinusBase=difference(per_arm["base"][i-1], per_arm["other"][i-1]))
                            for i in trials]
        for label in arms:
            metrics[cell, label]["trials"] = per_arm[label]
    return dict(revisions=arms, legacy=legacy, load=load, sha256=index, proof=proofs, paired=paired,
                counts=counts, digests=digests,
                metrics={f"{cell}-{arm}": row for (cell, arm), row in metrics.items()})


def tables(result):
    """The published rows, including the single decimal rounding step at display time."""
    roles = dict(admission="Primary, ingress + admission", primary="Primary, worker",
                 frozen="Primary, frozen", prior="Each prior, frozen",
                 mean="Primary, rolling step", publish="Output, mean + publication")
    for key, title in roles.items():
        if key in result["counts"]:
            yield "| " + " | ".join([title, *map(str, result["counts"][key])]) + " |"
    hashes = result["digests"]
    for w in ("W1", "W2"):
        if w + "-raw-1" in hashes and w + "-raw-5" in hashes:
            yield f"| {w} | `{hashes[w + '-raw-1']}` | `{hashes[w + '-raw-5']}` |"
    for cell, s in result["metrics"].items():
        w, kind, n, arm = cell.split("-")
        if arm != "base":
            continue
        title = w + {"dense": " D ", "sparse": " S ", "raw": " × "}[kind] + n
        def emit(formats, *numbers):
            columns = [format(x, spec) for x, spec in zip(numbers, formats.split(), strict=True)]
            return "| " + " | ".join([title, *columns]) + " |"
        spread = f"{s['stageLow']:.2f}–{s['stageHigh']:.2f}"
        if kind == "raw":
            yield emit(".2f .2f .2f s", s["ingressMs"], s["lane"], s["primaryFrozen"], spread)
        else:
            yield emit(".0f .0f .0f .0f .3f .3f .3f .2f .2f .2f s .2f",
                       s["Materialized"], s["ManifestBytes"], s["Parsed"], s["Selected"], s["lockMs"],
                       s["acceptGate"], s["lifecycleGateWait"], s["binding"], s["reader"], s["select"], spread, s["refresh"])
        if not result["legacy"]:
            retry = f"{s['retryBinding']:.2f}" if kind != "raw" else "—"
            yield emit(".2f s .2f s .0f .4f .0f", s["ingressMs"], f"{s['ingressLow']:.2f}–{s['ingressHigh']:.2f}",
                       s["initialize"], retry, s["Callbacks"], s["CallbackMs"], s["CallbackBytes"])
            if kind == "raw":
                bounds = [proof["ownership"] for name, proof in result["proof"].items()
                          if name.startswith(f"{w}-raw-{n}-") and name.endswith("-base.json")]
                cap = max(sum(x["putCapacityBytes"]) for x in bounds)
                yield emit(".0f .0f .0f .0f .0f .0f", max(x["versions"] for x in bounds), bounds[0]["processing"],
                           bounds[0]["getCopies"], cap, max(x["buffersAtMost"] for x in bounds),
                           max(x["bytesAtMost"] for x in bounds))
            else:
                intervals = [f"{s[k + 'Min']}–{s[k + 'Max']}" for k in
                             ("restoredFrames", "restoredBackfilled", "pending", "restoredBytes",
                              "afterFrames", "afterBytes")]
                yield emit(".0f s s s s .0f .0f s s .0f", s["resets"], *intervals[:4], s["restoresWithDebt"],
                           s["preMax"], *intervals[4:], s["postBackfilledMax"])
        yield emit(".2f s .2f .2f .2f .2f .0f .0f .0f .0f", s["ms"], f"{s['low']:.2f}–{s['high']:.2f}",
                   s["p95"], s["ops"], s["cpuMs"], s["cpuSeconds"], s["allocated"], s["gen2"], s["rssMiB"], s["peakMiB"])


def receipts(result):
    """Compact, public-safe evidence. Rows bind all trial metrics and raw file hashes."""
    yield {"revisions": result["revisions"], "index": sha(encoded(result["sha256"])),
           "legacy": result["legacy"], "tables": sha(encoded(list(tables(result))))}
    for key, summary in result["metrics"].items():
        cell, arm = key.rsplit("-", 1)
        trials = summary["trials"]
        names = [f"{cell}-{i}-{arm}.json" for i in range(1, len(trials) + 1)]
        proofs = [result["proof"][name] for name in names]
        require(all(p["payloads"] == proofs[0]["payloads"] for p in proofs), "Payload traces disagree")
        yield dict(cell=key, identity=proofs[0]["identity"], windows=proofs[0]["payloads"],
                   trials=sha(encoded(trials)), files=[result["sha256"][name] for name in names],
                   observations=[p.get("observations") for p in proofs],
                   ownership=[p["ownership"] for p in proofs] if proofs[0]["ownership"] else None,
                   stats={k: v for k, v in summary.items() if k != "trials"})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--legacy", action="store_true")
    parser.add_argument("--partial", action="store_true", help="explicit smoke subset")
    parser.add_argument("--details", type=Path, required=True, help="fresh folder for per-window counters and WAL states")
    parser.add_argument("--check", type=Path, help="verify published rows in this README")
    args = parser.parse_args()
    result = summarize(args.directory, args.legacy, args.partial, args.details)
    rows = list(tables(result))
    if args.check:
        text = args.check.read_text().splitlines()
        for row in rows:
            require(text.count(row) == 1, f"Missing or different published row: {row}")
    (args.details / "rows.md").write_text("\n".join(rows) + "\n")
    with (args.details / "receipt.jsonl").open("wb") as output:
        for receipt in receipts(result):
            output.write(encoded(receipt) + b"\n")
    print(json.dumps(result, indent=2, allow_nan=False))
