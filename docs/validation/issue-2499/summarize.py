"""Check matched output identity and tabulate the complete set of #2499 trials."""
from collections import Counter
import json
from math import ceil
from pathlib import Path
from statistics import mean, median
import sys


def identity(run):
    fields = ("index", "primary", "ChecksumSha256", "sources", "product",
              "CommittedManifestSha256", "CaptureGraphRevisionId")
    return [run["hashes"], *[[s[key] for key in fields] for s in run["samples"]]]


def stats(runs):
    samples = [s for run in runs for s in run["samples"]]
    medians = [median(s["elapsedMs"] for s in run["samples"]) for run in runs]
    times = sorted(s["elapsedMs"] for s in samples)
    probes = [s["probe"] for s in samples]
    stages = [p["Milliseconds"] for p in probes]
    results = {
        "ms": median(medians), "min": min(medians), "max": max(medians),
        "p95": times[ceil(len(times) * .95) - 1], "ops/s": 1000 / mean(times),
        "cpuMs": mean(s["cpuMs"] for s in samples), "bytes/op": mean(s["bytes"] for s in samples),
        "gen2": sum(s["collections"] for s in samples), "peakMiB": max(s["peak"] for s in samples) / 2**20,
        "lockMs": median(s["lockMs"] for s in samples),
    }
    results.update({name: median(t[name] for t in stages)
                    for name in ("acceptGate", "lifecycleGateWait", "binding", "reader", "select", "refresh")})
    if samples[0]["product"]:
        results["lane"] = median(t["lane"] for t in stages)
        results["primaryFrozen"] = median(t.get("frozen-" + s["primary"].replace("-", ""), 0)
                                          for t, s in zip(stages, samples))
        # Keep the phases separate even when the one-frame mean has the raw SHA.
        counts = []
        for s in samples:
            primary = s["ChecksumSha256"]
            product = s["product"]["ChecksumSha256"]
            by_payload = Counter()
            for event in s["probe"]["Transfers"]:
                stage, op, sha = event["Stage"], event["Operation"], event["Sha256"]
                if stage == "publish" or (stage == "mean" and op == "processing.hash"):
                    if sha != product:
                        raise ValueError("Unexpected output digest")
                    role = "output"
                elif sha == primary:
                    role = "primary"
                else:
                    role = "prior"
                by_payload[role, stage, op] += 1
            counts.append(by_payload)
        if not all(count == counts[0] for count in counts):
            raise ValueError("Operation counts changed across samples. Inspect the individual payload events.")
        results["transfers/op"] = {".".join(key): value for key, value in sorted(counts[0].items())}
    else:
        for name in ("Queried", "Materialized", "ManifestBytes", "Parsed", "Selected"):
            results[name] = median(p[name] for p in probes)
    return {key: round(value, 5) if isinstance(value, float) else value for key, value in results.items()}


def summarize(directory):
    env = json.loads((directory / "environment.json").read_text())
    for cell in env["cells"]:
        reference = None
        for label, revision in env["revisions"].items():
            runs = []
            for trial in range(1, env["trials"] + 1):
                path = directory / f"{cell}-{trial}-{label}.json"
                run = json.loads(path.read_text())
                if (run["revision"] != revision or "-".join(run["cell"]) != cell or
                        run["warmups"] != 5 or len(run["samples"]) != 30):
                    raise ValueError(f"Wrong trial metadata in {path}")
                if reference is None:
                    reference = identity(run)
                if identity(run) != reference:
                    raise ValueError(f"Input, output or provenance mismatch in {path}")
                runs.append(run)
            yield {"cell": cell, "label": label, **stats(runs)}


if __name__ == "__main__":
    print(json.dumps(list(summarize(Path(sys.argv[1]))), indent=2))
