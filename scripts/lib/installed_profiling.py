"""Prepare an offline #244 run sheet or screen a private installed trial block. Never start services."""

import argparse
from collections import defaultdict
import hashlib
import math
import os
from pathlib import Path
import statistics
import subprocess
import sys
import time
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


# A dated comparison against independently held operator inputs. The operator
# authenticates both channels and checks revocation. This tool cannot do so.
MAX_CHECK_AGE = 900


def check_ancestry(commit, tip):
    require(release.is_commit(commit) and release.is_commit(tip), "invalid development identity")

    # Use the operator's fetched checkout, never a branch or repository from the kit.
    def git(*args):
        try:
            return subprocess.run(
                ["git", "--no-replace-objects", *args], cwd=silo.REPO, timeout=15, check=True,
                env={"PATH": os.environ["PATH"], "GIT_NO_LAZY_FETCH": "1", "GIT_ALLOW_PROTOCOL": ""},
                stdin=subprocess.DEVNULL, stderr=subprocess.DEVNULL, stdout=subprocess.PIPE, text=True,
            ).stdout.strip()
        except subprocess.SubprocessError:
            raise QualificationError("development ancestry unavailable") from None

    origin = git("config", "--get-all", "remote.origin.url").removesuffix(".git")
    require(origin in {prefix + assets.REPOSITORY for prefix in
                       ("https://github.com/", "git@github.com:", "ssh://git@github.com/")}, "unexpected origin")
    require(git("rev-parse", "--verify", "refs/remotes/origin/development/v1^{commit}") == tip and
            git("rev-parse", "--verify", commit + "^{commit}") == commit, "development identity changed")
    git("merge-base", "--is-ancestor", commit, tip)


def operator_inputs(args, plan=None):
    directory = private(canonical(args.operator_dir))
    roots = [silo.REPO, canonical(args.release_dir)]
    if plan is None:
        roots.append(canonical(args.output, exists=False))
    else:
        roots.append(canonical(args.kit))
        if hasattr(args, "root"):
            roots.extend(canonical(path, exists=False) for path in (args.root, args.output))
    require(all(not directory.is_relative_to(p) and not p.is_relative_to(directory) for p in roots),
            "operator inputs must be separate")
    check = release.read_json_object(private_data(directory / "operator.json"), "operator comparison")
    fields = {"schema", "status", "branch", "developmentTip", "checkedAt", "expiresAt", "phase", "logLevel",
              "sourceCommit", "platform", "ownerBuildRef", "checksumsSha256", "builderReceiptSha256"}
    if plan is not None:
        fields.update(("camera", "planSha256"))
    require(set(check) == fields and check["schema"] == "installed-profiling-operator/1" and
            check["status"] == "approved" and check["branch"] == "development/v1" and
            check["platform"] in ("amd64", "arm64") and type(check["ownerBuildRef"]) is str and
            release.SHA256.fullmatch(check["checksumsSha256"]) and release.SHA256.fullmatch(check["builderReceiptSha256"]),
            "invalid operator comparison")
    if plan is None:
        require(check["phase"] == "package" and check["sourceCommit"] == args.commit and
                check["platform"] == args.platform and check["ownerBuildRef"] == args.owner_build_ref and
                check["checksumsSha256"] == args.expect_checksums_sha256 and check["logLevel"] == args.log_level,
                "package outside verified scope")
    else:
        require(check["phase"] == "rehearse" and check["camera"] == args.camera and
                check["planSha256"] == args.plan_sha256 and check["logLevel"] == plan["logLevel"] and
                all(check[key] == plan["package"][key] for key in ("sourceCommit", "platform", "checksumsSha256")),
                "rehearsal outside verified scope")
    check_ancestry(check["sourceCommit"], check["developmentTip"])
    builder = read_record(directory / "builder.json", check["builderReceiptSha256"])
    check_freshness(check)
    return check, builder


def check_freshness(check):
    now = int(time.time())
    require(type(check["checkedAt"]) is int and type(check["expiresAt"]) is int and
            now - MAX_CHECK_AGE <= check["checkedAt"] <= now < check["expiresAt"], "stale operator comparison")


def checked_package(args, plan=None):
    check, builder = operator_inputs(args, plan)
    proof = builder.get("release")
    require(isinstance(proof, dict) and isinstance(proof.get("verificationEvidence"), str),
            "missing builder evidence")
    commit, platform = check["sourceCommit"], check["platform"]
    directory = canonical(args.release_dir)
    options = assets.parser().parse_args([
        "--commit", commit, "--release-dir", str(directory), "--platform", platform,
        "--expect-checksums-sha256", check["checksumsSha256"],
        "--owner-build-ref=" + check["ownerBuildRef"], "--verification-evidence=" + proof["verificationEvidence"],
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
                  if item["platform"] == "linux/" + platform]
        require(len(native) == 1 and native[0]["name"].endswith(".oci.tar") and
                native[0]["sha256"] == sums.get(native[0]["name"]) and
                all(release.IMAGE_DIGEST.fullmatch(native[0][field]) for field in ("manifestDigest", "configDigest")),
                "missing or inconsistent native archive")
        require(len([n for n in sums if n.endswith(".bundle.tar.gz") and not n.startswith("openngc-")]) == 1,
                "expected one star catalog")
        assets.require_unchanged(directory, fd, snapshot)
    finally:
        os.close(fd)
    # The builder procedure may omit --platform. Always check the actual
    # selected archive above and require an exact match if a platform is given.
    if "installedObservations" not in builder:
        del receipt["installedObservations"]
    require(encode(receipt) == encode(builder), "builder receipt does not match verified assets")
    # Hashing the assets can be slow. Reject an expired or changed comparison.
    require(operator_inputs(args, plan) == (check, builder), "operator inputs changed")
    installer = "hvo-sky-install-linux-" + ("x64" if platform == "amd64" else "arm64")
    return check, {"platform": platform, "installerSha256": sums[installer],
                   "manifestDigest": native[0]["manifestDigest"], "configDigest": native[0]["configDigest"],
                   "sourceCommit": commit, "checksumsSha256": check["checksumsSha256"]}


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
        check, identity = checked_package(args)
        # Keep a binding, never a locally generated passing receipt.
        files["build.json"] = encode({"preparedAt": int(time.time()),
                                      "builderReceiptSha256": check["builderReceiptSha256"]})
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


def private_data(path):
    private(path, directory=False)
    require(path.stat().st_nlink == 1 and path.stat().st_size <= 8 * MIB, "invalid evidence file")
    return path.read_bytes()


def read_record(path, expected):
    data = private_data(path)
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


def check_use(args):
    plan = load_kit(args)
    kit = Path(args.kit)
    require(plan["qualification"] == "incomplete" and
            set(plan["files"]) == {"W1.json", "W2.json", "collector.yaml", "build.json"} and
            all(private_data(kit / (camera + ".json")) == fixture(camera).encode() for camera in PROFILES) and
            private_data(kit / "collector.yaml") == (silo.REPO / "docs/profiling/collector.yaml").read_bytes(),
            "unexpected kit configuration")
    binding = read_record(kit / "build.json", plan["files"]["build.json"])
    check, identity = checked_package(args, plan)
    require(plan["package"] == identity and set(binding) == {"preparedAt", "builderReceiptSha256"} and
            binding["builderReceiptSha256"] == check["builderReceiptSha256"] and
            type(binding["preparedAt"]) is int and 0 < binding["preparedAt"] < check["checkedAt"],
            "need a new independent check of this prepared build")
    require(load_kit(args) == plan, "kit changed during comparison")
    return plan, check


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
            sub.add_argument("--operator-dir", required=True)
    use = commands.add_parser("check-use", help="compare independently checked inputs before staging a receiver")
    for parameter in ("kit", "plan-sha256", "release-dir", "operator-dir"):
        use.add_argument("--" + parameter, required=True)
    use.add_argument("--camera", required=True, choices=PROFILES)
    check = commands.add_parser("screen", help="check sealed inputs and arithmetic only, never issue a pass")
    for parameter in ("kit", "plan-sha256", "packet", "index-sha256"):
        check.add_argument("--" + parameter, required=True)
    args = parser.parse_args(argv)
    try:
        silo.check_python()
        if args.command == "screen":
            return screen(args)
        if args.command == "check-use":
            check_use(args)
            print(encode({"bindingsMatch": True, "qualification": "incomplete"}))
        else:
            prepare(args)
        return 0
    except (OSError, ValueError, TypeError, KeyError, AttributeError, OverflowError, QualificationError,
            assets.VerificationError) as error:
        # Never echo arbitrary packet contents, locations or approval metadata.
        print("Profiling input refused (" + type(error).__name__ + "). Check the private kit and packet.", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
