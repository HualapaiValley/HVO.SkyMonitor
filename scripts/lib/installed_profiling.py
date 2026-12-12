"""Prepare an offline #244 run sheet or screen a private installed trial block. Never start services."""

import argparse
from collections import defaultdict
import hashlib
import math
import os
from pathlib import Path
import statistics
import sys
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
import cameraagent_silo_qualification as silo
from cameraagent_silo_runtime import QualificationError, canonical, create_file, digest, encode, private, require
import wave4_release as release
import wave4_release_verifier as assets

COLLECTOR = "otel/opentelemetry-collector-contrib@sha256:f2f01157055a9b2aab9df7118e1f1c9abf345e99b23bc7a2bc791db374a7d0f6"
PROFILES = {"W1": ("virtual-asi174.full.json", 4_708_352), "W2": ("virtual-asi178mc.full.json", 12_879_360)}
BLOCKS = ("W1", "W2", "W3MP", "W4-1", "W4-4", "W4-8")
ARMS = ("Disabled", "Baseline", "Enabled", "ObserverOff")
# Each arm occupies every position once in the first four rounds.
ORDERS = ("0132", "1203", "2310", "3021", "2031")
MIB = 1024**2
ROLES = ("preflight", "measurements", "integrity", "collector", "silo", "escalation", "paging")
WINDOWS = {"stopped": 120, "stalled": 120, "scrapeLost": 150, "siloStopped": 60, "ioBurst": 60}
LIMITS = {"cpuAndAllocationPct": 5, "p95Pct": 5, "minThroughputPct": 95, "memoryPct": 5,
          "memoryFloorBytes": 4 * MIB, "collectorCores": 0.05, "collectorRssBytes": 128 * MIB,
          "maxSamples": 16000, "maxBodyBytes": 4_000_000, "drainSeconds": 600}


def fixture(workload):
    source = silo.REPO / "src" / silo.APP / PROFILES[workload][0]
    config = release.read_json_object(source.read_bytes(), "full camera profile")
    config["centeredExposure"] = {"cameraId": "virtual-sky-1", "executionVersion": "cameraagent-centered-exposure-v1"}
    silo.configure_qualification_exposure(config)
    config["rig"]["pipeline"]["captureInterval"] = "00:00:20"
    for profile in config["schedule"]["setpointProfiles"]:
        profile["captureInterval"] = "00:00:20"
    # Same scene and preview steps as TelemetryWorkload.Profile. Keep real scheduled UTC.
    config["pipeline"]["steps"] = [
        {"id": "scene", "type": "ProjectedScene", "order": 5, "dependsOn": ["$raw"]},
        {"id": "preview", "type": "Preview", "order": 10, "dependsOn": ["$raw"]},
    ]
    sensor = silo._extract_expected_fixture_identity(config)["sensor"]
    require(sensor["widthPixels"] * sensor["heightPixels"] * 2 == PROFILES[workload][1] and
            config["module"]["options"]["seed"] == 2025 and
            config["rig"]["sensor"]["pixelFormat"] == ("Mono16" if workload == "W1" else "BayerRggb16"),
            "unexpected canonical fixture")
    return encode(config)


def package(args):
    # A trusted checksum supplied separately is mandatory even for a local development package.
    require(release.is_commit(args.commit), "expected a pinned development commit")
    directory = canonical(args.release_dir)
    options = assets.parser().parse_args([
        "--commit", args.commit, "--release-dir", str(directory), "--platform", args.platform,
        "--expect-checksums-sha256", args.expect_checksums_sha256,
        "--owner-build-ref", args.owner_build_ref, "--verification-evidence", "build.json",
    ])
    assets.validate_arguments(options)
    receipt = {"schemaVersion": 1, "attestationsVerified": False}
    fd = os.open(directory, assets.DIRECTORY_FLAGS)
    try:
        snapshot = assets.release_snapshot(fd)
        assets.verify_release(options, directory, fd, receipt)
        with assets.release_file(fd, assets.MANIFEST, snapshot[1][assets.MANIFEST]) as source:
            manifest = release.read_json_object(source.read(), "release.json")
        sums = receipt["assetChecksums"]
        silo.check_pre_beta_manifest(manifest, directory, sums)
        native = [item for item in manifest["images"]["cameraAgent"]["offlineArchives"]
                  if item["platform"] == "linux/" + args.platform]
        require(len(native) == 1 and native[0]["name"].endswith(".oci.tar") and
                native[0]["sha256"] == sums.get(native[0]["name"]) and
                all(release.IMAGE_DIGEST.fullmatch(native[0][field]) for field in ("manifestDigest", "configDigest")),
                "missing or inconsistent native archive")
        require(len([n for n in sums if n.endswith(".bundle.tar.gz") and not n.startswith("openngc-")]) == 1,
                "expected one star catalog")
        assets.require_unchanged(directory, fd, snapshot)
    finally:
        os.close(fd)
    installer = "hvo-sky-install-linux-" + ("x64" if args.platform == "amd64" else "arm64")
    return receipt, {"platform": args.platform, "installerSha256": sums[installer],
                     "manifestDigest": native[0]["manifestDigest"], "configDigest": native[0]["configDigest"],
                     "sourceCommit": args.commit, "checksumsSha256": args.expect_checksums_sha256}


def schedule(block):
    camera = "W1" if block == "W1" else "W2"
    count = 100 if block == "W3MP" else 30
    return {"camera": camera, "warmup": 5, "captures": count,
            "rawBytesPerTrial": (5 + count) * PROFILES[camera][1],
            "metadataRecords": 10000 if block == "W3MP" else 0,
            "concurrency": int(block[-1]) if block.startswith("W4") else 0,
            "requests": 200 if block.startswith("W4") else 0,
            "warmupRequests": 20 if block.startswith("W4") else 0,
            "trials": [{"round": number, "arm": ARMS[int(index)], "id": uuid.uuid4().hex}
                       for number, order in enumerate(ORDERS, 1) for index in order]}


def prepare(args):
    target = canonical(args.output, exists=False)
    private(target.parent)
    require(not os.path.lexists(target) and not target.is_relative_to(silo.REPO),
            "use a fresh private output outside the worktree")
    files = {key + ".json": fixture(key) for key in PROFILES}
    files["collector.yaml"] = (silo.REPO / "docs/profiling/collector.yaml").read_text()
    identity = None
    if args.command == "package":
        require(not target.is_relative_to(canonical(args.release_dir)), "output intersects package")
        receipt, identity = package(args)
        files["build.json"] = encode(receipt)
    blocks = {key: schedule(key) for key in BLOCKS}
    plan = {"schema": "installed-profiling/1", "kind": args.command, "qualification": "incomplete",
            "package": identity, "collector": COLLECTOR, "logLevel": args.log_level, "limits": LIMITS,
            "cadenceSeconds": 20, "blocks": blocks, "faultSeconds": WINDOWS,
            "files": {name: hashlib.sha256(data.encode()).hexdigest() for name, data in files.items()}}
    target.mkdir(mode=0o700)
    for name, data in files.items():
        create_file(target / name, data)
    # Only the last file identifies a complete kit. Retain partial output on interruption.
    create_file(target / "plan.json", encode(plan))
    print(encode({"kind": args.command, "planSha256": digest(target / "plan.json"),
                  "totalTrials": sum(len(block["trials"]) for block in blocks.values()),
                  "rawBytes": sum(block["rawBytesPerTrial"] * len(block["trials"]) for block in blocks.values()),
                  "qualification": "incomplete"}))


def read_record(path, expected):
    private(path, directory=False)
    require(path.stat().st_nlink == 1 and path.stat().st_size <= 8 * MIB, "invalid evidence file")
    data = path.read_bytes()
    require(hashlib.sha256(data).hexdigest() == expected, "evidence digest mismatch")
    return release.read_json_object(data, "private evidence")


def number(value):
    require(type(value) in (int, float) and 0 <= value <= 2**63 - 1, "invalid measurement")
    return value


def count(value):
    require(type(value) is int, "expected an integer count")
    return number(value)


def timings(row, field, size, *, burst=1):
    values = row[field]
    require(isinstance(values, list) and len(values) == size and size >= 30 and size % burst == 0,
            "wrong timing population")
    # Requests within a burst share resource pressure. Count each burst once.
    ordered = sorted(max(number(x) for x in values[i:i + burst]) for i in range(0, size, burst))
    result = {field + "Median": statistics.median(ordered), field + "Max": ordered[-1]}
    if len(ordered) >= 30:
        result[field + "P95"] = ordered[math.ceil(len(ordered) * .95) - 1]
    return result


def measurements(block, rows, faults):
    expected = block["trials"]
    require(isinstance(rows, list) and len(rows) == len(expected), "incomplete trial block")
    results = defaultdict(list)
    violations = []
    for trial, row in zip(expected, rows):
        arm = trial["arm"]
        require(row["id"] == trial["id"] and row["arm"] == arm, "trial identity or order changed")
        size = block["captures"]
        if any(count(row[key]) for key in ("misses", "lost", "duplicates", "mismatches", "terminalWork",
                                           "oom", "reserveBreaches")) or count(row["verified"]) != size:
            violations.append(trial["id"] + "/integrity")
        if (number(row["drainSeconds"]) > LIMITS["drainSeconds"] or
                number(row["collectorCores"]) > LIMITS["collectorCores"] or
                count(row["collectorRssBytes"]) > LIMITS["collectorRssBytes"] or
                count(row["scrapeSamples"]) > LIMITS["maxSamples"] or
                count(row["scrapeBytes"]) > LIMITS["maxBodyBytes"]):
            violations.append(trial["id"] + "/resource")
        if arm != "Disabled":
            require(row["collectorRssBytes"] > 0 and row["collectorCores"] > 0,
                    "missing active Collector resource observations")
        if (arm == "Disabled") != (row["scrapeSamples"] == 0) or (arm == "Disabled") != (row["scrapeBytes"] == 0):
            violations.append(trial["id"] + "/scrape")
        if block["metadataRecords"] and count(row["drainedMetadata"]) != block["metadataRecords"]:
            violations.append(trial["id"] + "/metadata")
        elapsed = number(row["seconds"])
        require(elapsed > 0, "missing elapsed time")
        require(elapsed >= (size - 1) * 20, "elapsed time shorter than the schedule")
        metrics = {"cpuMsPerCapture": number(row["cpuMs"]) / size, "throughput": size / elapsed}
        for field in ("startMs", "publicationMs"):
            metrics.update(timings(row, field, size))
        if block["requests"]:
            metrics.update(timings(row, "requestMs", block["requests"], burst=block["concurrency"]))
        if arm != "ObserverOff":
            metrics.update(allocationRate=count(row["allocatedBytes"]) / elapsed,
                           rss=count(row["rssBytes"]), loh=count(row["lohBytes"]))
        require(all(math.isfinite(v) and v > 0 for k, v in metrics.items() if k != "loh"),
                "missing or unresolved measurement")
        results[arm].append(metrics)
        if arm == "Enabled" and faults is not None:
            check_faults(trial["id"], faults[trial["id"]], violations)
    summary = {}
    for arm, trials in results.items():
        summary[arm] = {}
        for key in trials[0]:
            values = [item[key] for item in trials]
            summary[arm][key] = [min(values), statistics.median(values), max(values)]
    comparisons = {}
    for left, right in (("Disabled", "Baseline"), ("Baseline", "Enabled"), ("ObserverOff", "Baseline")):
        differences = {}
        for key, (_, base, _) in summary[left].items():
            current = summary[right][key][1]
            delta = current - base
            differences[key] = {"absolute": delta, "percent": 100 * delta / base if base else None}
            if left != "Baseline":
                continue
            if key in ("rss", "loh"):
                exceeded = delta > max(LIMITS["memoryFloorBytes"], base * LIMITS["memoryPct"] / 100)
            elif key == "throughput":
                exceeded = current < base * LIMITS["minThroughputPct"] / 100
            elif key in ("startMsP95", "publicationMsP95", "cpuMsPerCapture", "allocationRate"):
                budget = LIMITS["p95Pct" if key.endswith("P95") else "cpuAndAllocationPct"]
                exceeded = current > base * (100 + budget) / 100
            else:
                continue
            if exceeded:
                violations.append("Enabled/" + key)
        comparisons[right + "Vs" + left] = differences
    return {"minMedianMax": summary, "deltas": comparisons, "violations": violations,
            "qualification": "fail" if violations else "incomplete"}


def check_faults(identity, windows, violations):
    def duration(name, value):
        return WINDOWS[name] <= number(value) <= WINDOWS[name] + 5

    for name in ("stopped", "stalled"):
        row = windows[name]
        if (not duration(name, row["seconds"]) or count(row["acks"]) < 3 or
                count(row["previews"]) < 1 or count(row["missedExports"]) < 1 or
                count(row["freshMetrics65s"]) < 2 or count(row["freshSpans300s"]) < 1 or
                number(row["drainSeconds"]) > 300 or count(row["dropsAfterRecovery"]) or
                row["unchangedProcess"] is not True or row["independentScrape"] is not True or
                (name == "stalled" and count(row["heldRequests"]) < 1)):
            violations.append(identity + "/" + name)
        count(row["observedDrops"])
    if (not duration("scrapeLost", windows["scrapeLost"]["seconds"]) or windows["scrapeLost"]["alertAndRecovery"] is not True or
            windows["scrapeLost"]["pushContinued"] is not True):
        violations.append(identity + "/scrapeLost")
    storage = windows["silo"]
    if (not duration("siloStopped", storage["seconds"]) or count(storage["spooled"]) < 1 or
            number(storage["drainSeconds"]) > LIMITS["drainSeconds"] or
            storage["degradedThenReady"] is not True or storage["exactReadback"] is not True or
            not duration("ioBurst", storage["burstSeconds"])):
        violations.append(identity + "/silo")


def load_kit(args):
    kit = private(canonical(args.kit))
    plan = read_record(kit / "plan.json", args.plan_sha256)
    require(plan["schema"] == "installed-profiling/1" and plan["kind"] == "package" and
            release.is_commit(plan["package"]["sourceCommit"]) and plan["logLevel"] in ("Information", "Warning") and
            plan["limits"] == LIMITS and plan["collector"] == COLLECTOR and plan["faultSeconds"] == WINDOWS and
            plan["cadenceSeconds"] == 20 and set(plan["blocks"]) == set(BLOCKS),
            "need a matching package plan, never a rehearsal")
    seen = set()
    for key in BLOCKS:
        block = plan["blocks"][key]
        expected = schedule(key)
        for trial, original in zip(block["trials"], expected["trials"], strict=True):
            identity = trial["id"]
            require(uuid.UUID(identity).hex == identity and identity not in seen, "reused trial identity")
            seen.add(identity)
            original["id"] = identity
        require(block == expected, "trial plan changed")
    for name in ("W1.json", "W2.json", "collector.yaml", "build.json"):
        path = private(kit / name, directory=False)
        require(digest(path) == plan["files"][name], "kit input changed")
    return plan


def screen(args):
    plan = load_kit(args)
    packet = private(canonical(args.packet))
    index = read_record(packet / "index.json", args.index_sha256)
    require(index["planSha256"] == args.plan_sha256 and index["block"] in BLOCKS and
            set(index["artifacts"]) == set(ROLES), "wrong plan, block or artifact set")
    records = {name: read_record(packet / (name + ".json"), index["artifacts"][name]) for name in ROLES}
    require(all(records.values()), "empty evidence role")
    require(records["preflight"]["package"] == plan["package"], "installed identity differs")
    key = index["block"]
    block = plan["blocks"][key]
    faults = None
    if key in PROFILES:
        ids = {t["id"] for t in block["trials"] if t["arm"] == "Enabled"}
        receivers, stores = records["collector"]["windows"], records["silo"]["windows"]
        require(set(receivers) == set(stores) == ids, "missing or extra outage windows")
        faults = {i: dict(receivers[i], silo=stores[i]) for i in ids}
    result = measurements(block, records["measurements"]["trials"], faults)
    print(encode(result))
    return 1 if result["violations"] else 0


def main(argv=None):
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for mode in ("rehearse", "package"):
        sub = commands.add_parser(mode, help="generate a private run sheet, without starting any workload")
        sub.add_argument("--output", required=True)
        sub.add_argument("--log-level", choices=("Information", "Warning"), default="Information")
        if mode == "package":
            sub.add_argument("--commit", required=True)
            sub.add_argument("--platform", choices=("amd64", "arm64"), required=True)
            sub.add_argument("--release-dir", required=True)
            sub.add_argument("--expect-checksums-sha256", required=True)
            sub.add_argument("--owner-build-ref", required=True)
    check = commands.add_parser("screen", help="check sealed inputs and arithmetic only, never issue a pass")
    for parameter in ("kit", "plan-sha256", "packet", "index-sha256"):
        check.add_argument("--" + parameter, required=True)
    args = parser.parse_args(argv)
    try:
        silo.check_python()
        if args.command == "screen":
            return screen(args)
        prepare(args)
        return 0
    except (OSError, ValueError, TypeError, KeyError, AttributeError, OverflowError, QualificationError,
            assets.VerificationError) as error:
        # Never echo arbitrary packet contents, locations or approval metadata.
        print("Profiling input refused (" + type(error).__name__ + "). Check the private kit and packet.", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
