"""Fail closed on incomplete trials. Only #2499's measured path is specified here."""
from collections import Counter
from math import isfinite
from uuid import UUID

SIZES = {"W1": 1936 * 1216 * 2, "W2": 3096 * 2080 * 2}
GET = "fixture.get.copy silo.get silo.hash "
PUT = "spool.hash spool.write fixture.put fixture.buffer.copy fixture.array.copy fixture.hash " + GET * 3
TIMES = {"acceptGate", "lifecycleGateWait", "binding", "reader", "select", "refresh"}


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def frozen_key(artifact):
    return "frozen-" + UUID(artifact).hex


def timings(probe, names):
    measured = probe["Milliseconds"]
    require(set(measured) == names, f"Timing keys changed: {set(measured) ^ names}")
    require(all(isfinite(v) and v >= 0 for v in measured.values()), "Invalid duration")


def payloads(sample, length):
    """Match exact ordered events, before aggregating. Output can alias the input digest."""
    primary = sample["ChecksumSha256"]
    product = sample["product"]
    observed = sample["probe"]["Transfers"]
    expected = []
    rows = []

    def record(stage, operations, digest, artifact, position=None):
        start = len(expected)
        for op in operations.split():
            expected.append(dict(Stage=stage, Operation=op, Sha256=digest, Bytes=length))
        actual = observed[start:len(expected)]
        rows.append(dict(stage=stage, position=position, artifact=artifact, sha256=digest,
                         bytesEach=length, operations=dict(Counter(x["Operation"] for x in actual))))

    record("accept", "ingress.hash stage.write", primary, sample["primary"])
    if product:
        record("admission", PUT, primary, sample["primary"])
        record("primary", GET + "reconstruct.hash", primary, sample["primary"])
        sources = sample["sources"]
        for offset, source in enumerate(sources, 1 - len(sources)):
            record("frozen", GET + "processing.hash", source["ChecksumSha256"], source["ArtifactId"], offset)
        record("mean", "rolling.copy", primary, sample["primary"])
        record("mean", "processing.hash", product["ChecksumSha256"], product["ArtifactId"])
        record("publish", PUT, product["ChecksumSha256"], product["ArtifactId"])
    require(observed == expected, f"Payload sequence, identity, operation or length changed at {sample['index']}")
    return rows


def checkpoints(run):
    states = run["checkpoints"]
    require(run["sqlite"] == "3.53.3" and run["pageSize"] > 0, "Check SQLite NOOP support")
    require([x["index"] for x in states] == list(range(35)), "Missing WAL observation")
    for row in states:
        restored, before, after = (row[k] for k in ("restored", "before", "after"))
        require(restored["Frames"] > 0 and 0 <= restored["Backfilled"] <= restored["Frames"], "Restore not observed")
        require(restored["Bytes"] >= 32 + (run["pageSize"] + 24) * restored["Frames"], "Short restore WAL")
        require(row["truncate"] == [0, 0, 0], "Incomplete WAL reset")
        require(before == dict(Frames=0, Backfilled=0, Bytes=0), "Dirty WAL before admission")
        require(0 < after["Frames"] < 1000 and after["Backfilled"] == 0, "Unexpected WAL backfill or size")
        require(after["Bytes"] == 32 + (run["pageSize"] + 24) * after["Frames"], "Inconsistent WAL length")


def occupancy(run, inputs, length):
    """Upper bound on logical full-frame ownership. Sum even disjoint transients within one operation."""
    rows = run["ownership"]
    require([o["index"] for o in rows] == list(range(35)), "Missing occupancy observation")
    stored = set()
    for i, o in enumerate(rows):
        count = min(i + 1, inputs)
        frozen = [run["hashes"][j % 5] for j in range(i + 1 - count, i + 1)]
        require(o["frozen"] == frozen, "Unexpected warm or timed window")
        stored.update((frozen[-1], o["output"]))
        require(sorted(stored) == sorted(o["retained"]), "Retained full-size versions changed")
        require(o["DestinationArrays"] == count + 1 and o["copies"] == 1, "Processing buffers changed")
        require(o["gets"] == 7 + count, "Served buffer count changed")
        caps = o["PutCapacities"]
        require(len(caps) == 2 and min(caps) >= length, "Missing PUT buffer capacities")
        require(o["verificationGets"] == o["verificationDestinations"] == int(i >= 5), "Verification buffers changed")
        if i >= 5:
            sample = run["samples"][i - 5]
            require(o["output"] == sample["product"]["ChecksumSha256"], "Wrong retained output")
            require(all(o[k] == sample["probe"][k] for k in ("DestinationArrays", "PutCapacities")),
                    "Wrong ownership counters")
    # Fixed inputs + oracle, persistent versions, destination arrays + current copy + mean,
    # GET stream clones, both PUT arrays, verification GET and destination. Reserve both
    # PUT streams at actual maximum backing capacity, even if a PUT array entered the store.
    processing = inputs + 3
    exact = 6 + len(stored) + processing + (7 + inputs) + 2 + 2
    capacities = [max(o["PutCapacities"][j] for o in rows) for j in range(2)]
    return dict(fixture=6, versions=len(stored), processing=processing, getCopies=7 + inputs,
                putArrays=2, putCapacityBytes=capacities, verification=2,
                buffersAtMost=exact + 2, bytesAtMost=exact * length + sum(capacities))


def validate(run, cell, revision, label, trial, legacy=False):
    workload, kind, size = cell.split("-")
    size = int(size)
    raw = kind == "raw"
    length = SIZES[workload]
    require(run["revision"] == revision and run["cell"] == cell.split("-") and run["seed"] == 2025
            and run["warmups"] == 5 and run["runtime"] == ".NET 10.0.15" and run["IsServerGC"] is False,
            "Wrong trial metadata")
    if not legacy:
        require((run["label"], run["trial"]) == (label, trial), "Wrong arm or trial")
        require(not run["checkpoints" if raw else "ownership"], "Mixed measurement types")
    hashes = run["hashes"]
    samples = run["samples"]
    require(len(hashes) == len(set(hashes)) == 5, "Expected five distinct fixtures")
    require([s["index"] for s in samples] == list(range(5, 35)), "Missing or reordered sample")
    require(len({s["primary"] for s in samples}) == 30, "Duplicate primary")
    timings(run["startup"], {"initialize"})
    require(run["startup"]["Reconciliations"] == 1, "Wrong startup path")
    if raw:
        require(run["retry"] is None and len({s["product"]["ChecksumSha256"] for s in samples}) == (5 if size == 1 else 1),
                "Wrong publication output or retry")
    else:
        retry = run["retry"]
        timings(retry, TIMES - {"reader", "select"})
        require(retry["KeyedHits"] == retry["RetryChecks"] == 1 and
                retry["Queried"] == retry["Materialized"] == retry["Reconciliations"] == 0, "Wrong retry path")
        if not legacy:
            checkpoints(run)

    by_index = {s["index"]: s["primary"] for s in samples}
    windows = []
    for s in samples:
        i, p, sources = s["index"], s["probe"], s["sources"]
        count = size if raw else (5 if kind == "dense" else 1)
        require(s["ChecksumSha256"] == hashes[i % 5] and len(sources) == count and
                sources[-1] == dict(ArtifactId=s["primary"], ChecksumSha256=s["ChecksumSha256"]),
                "Wrong primary or contributor count")
        require(len({src["ArtifactId"] for src in sources}) == count, "Repeated contributor ID")
        require(p["KeyedHits"] == p["RetryChecks"] == p["Reconciliations"] == 0, "Wrong fresh path")
        require(s["lockSamples"] == s["flushes"] == s["syncs"] == 2, "Unexpected lock or sync count")
        require(0 < s["ingressMs"] <= s["elapsedMs"] and 0 < s["workingSet"] <= s["peak"]
                and all(isfinite(s[k]) and s[k] >= 0 for k in ("lockMs", "bytes", "collections", "cpuMs")),
                "Missing or invalid sample metric")
        require(p["Selected"] == count and p["Parsed"] == (2 if kind == "sparse" else count)
                and p["Queried"] == p["Materialized"] == (i + 1 if raw else min(512, size)), "Wrong query counts")
        names = TIMES.copy()
        if raw:
            require(p["Stage"] == "publish" and s["product"], "No publication")
            if size == 1:
                require(s["product"]["ChecksumSha256"] == s["ChecksumSha256"], "One-input pixels differ")
            names.add("lane")
            for j, src in enumerate(sources, i + 1 - size):
                require(src["ChecksumSha256"] == hashes[j % 5] and
                        by_index.setdefault(j, src["ArtifactId"]) == src["ArtifactId"], "Bad frozen order")
                names.add(frozen_key(src["ArtifactId"]))
        else:
            require(p["Stage"] == "accept" and s["product"] is None, "Unexpected product")
            require(sources[:-1] == samples[0]["sources"][:-1] and
                    all(src["ChecksumSha256"] == hashes[0] for src in sources[:-1]), "Changed history")
        timings(p, names)
        if not legacy:
            require(p["Callbacks"] >= len(names) + len(p["Transfers"]) and
                    0 <= p["CallbackBytes"] <= s["bytes"] and 0 <= p["CallbackMs"] <= s["elapsedMs"],
                    "Invalid callback accounting")
        windows.append(dict(index=i, payloads=payloads(s, length)))
    return windows, occupancy(run, size, length) if raw and not legacy else None
