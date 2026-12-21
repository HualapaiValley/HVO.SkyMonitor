"""Validate the qualification Unit matrix and its evidence handoff."""

from pathlib import Path
import re
import runpy
import sys

import yaml


ROOT = Path(__file__).resolve().parents[2]
FULL_UNIT = runpy.run_path(str(ROOT / "scripts/ci:full-unit"))


class WorkflowLoader(yaml.SafeLoader):
    def construct_mapping(self, node, deep=False):
        self.flatten_mapping(node)
        mapping = super().construct_mapping(node, deep)
        if len(mapping) != len(node.value):
            raise ValueError("duplicate workflow mapping key")
        return mapping


def require(condition, message):
    if not condition:
        raise ValueError(message)


def validate(workflow, shards):
    jobs = workflow["jobs"]
    matrix = jobs["unit-shards"]
    unit = jobs["unit"]
    architecture = jobs["architecture"]
    coverage = jobs["coverage"]
    required = jobs["required"]
    same_repo = "(!startsWith(github.event_name, 'pull_request') || github.event.pull_request.head.repo.full_name == github.repository)"
    complete = "needs.changes.outputs.complete == 'true'"
    advisory_shards = "needs.changes.outputs.advisory_shards == 'true'"
    shard_selection = f"{complete} || {advisory_shards}"
    aggregate_selection = f"always() && ({shard_selection})"
    qualification_runner = (
        "${{ fromJSON(inputs.advisory && github.event_name == 'pull_request' && '[\"ubuntu-24.04\"]' || "
        "'[\"self-hosted\", \"linux\", \"x64\", \"hvo-skymonitor\", \"hvo-qualification\"]') }}"
    )
    checkout = "actions/checkout@"
    upload = "actions/upload-artifact@"
    download = "actions/download-artifact@"
    artifact = "unit-test-evidence"
    architecture_unit_artifact = "architecture-unit-evidence"

    def steps(job, names):
        require([step["name"] for step in job["steps"]] == names,
                f"{job.get('name', 'Unit shards')}: unexpected steps or step order")
        return job["steps"]

    def command(step, run, **keys):
        require(step == {"name": step["name"], "run": run, **keys},
                f"{step['name']}: unexpected command or execution context")

    def action(step, uses, inputs, **keys):
        require(step["uses"].startswith(uses) and
                step == {"name": step["name"], "uses": step["uses"], "with": inputs, **keys},
                f"{step['name']}: unexpected action, inputs or execution context")

    require("defaults" not in workflow and workflow.get("env") == {
        "DOTNET_NOLOGO": True, "DOTNET_CLI_TELEMETRY_OPTOUT": True,
    }, "unexpected inherited Unit execution context")
    for component in ("shared-libraries", "cameraagent-component"):
        require("defaults" not in jobs[component], f"{component}: unexpected supplemental Unit defaults")
    for job in ("unit-shards", "unit", "integration"):
        require(jobs[job].get("runs-on") == "ubuntu-24.04", f"{job} must run on ubuntu-24.04")
    common = {"name", "needs", "if", "runs-on", "timeout-minutes", "steps"}
    require(matrix.keys() == (common - {"name"}) | {"strategy", "env"} and matrix["timeout-minutes"] == 45
            and matrix["needs"] == ["changes", "catalog-contracts"] and matrix["if"] == shard_selection,
            "unexpected Unit shard job context or timeout")
    require(matrix["strategy"] == {"fail-fast": False, "matrix": {"shard": list(shards)}},
            "Unit shard matrix differs from the complete partition")
    require(matrix["env"] == {"DOCKER_HOST": FULL_UNIT["DOCKER_DISABLED"], "UNIT_SHARD": "${{ matrix.shard }}"},
            "Unit matrix must use the Docker-disabled endpoint and shard ID")
    (get_checkout, get_catalog, restore_catalog, setup, build, run, bind, publish) = steps(matrix, [
        "Checkout", "Download exact production catalog contracts", "Restore exact production catalog contract",
        "Setup .NET from global.json", "Restore and build shard projects", "Run Docker-disabled Unit shard",
        "Bind Unit shard evidence", "Upload Unit shard evidence",
    ])
    action(get_checkout, checkout, {"persist-credentials": False})
    delivery = {"if": "matrix.shard == 'delivery'"}
    action(get_catalog, download, {
        "name": "hyg-v44-contracts", "path": "${{ runner.temp }}/hyg-v44-contract-artifact",
    }, **delivery)
    require(restore_catalog.keys() == {"name", "if", "run"} and restore_catalog["if"] == delivery["if"]
            and 'test -d "$bundle_path"' in restore_catalog["run"]
            and '"$bundle_path" >> "$GITHUB_ENV"' in restore_catalog["run"],
            "the delivery Unit shard requires the restored catalog bundle")
    action(setup, "actions/setup-dotnet@", {"global-json-file": "global.json"})
    command(build, './scripts/ci:full-unit build "$UNIT_SHARD"')
    command(run, './scripts/ci:full-unit run "$UNIT_SHARD" TestResults/unit-shard')
    command(bind, './scripts/ci:artifact-provenance "unit-test-evidence-$UNIT_SHARD" unit-shards TestResults/unit-shard',
            **{"if": "always()"})
    upload_inputs = {"if-no-files-found": "error", "overwrite": True, "retention-days": 30}
    action(publish, upload, {"name": artifact + "-${{ matrix.shard }}", "path": "TestResults/unit-shard/", **upload_inputs},
           **{"if": "always()"})

    require(unit.keys() == common and unit["name"] == "Unit Tests"
            and unit["timeout-minutes"] == 45 and unit["needs"] == ["changes", "unit-shards", "architecture"]
            and unit["if"] == aggregate_selection, "Unit Tests must gate the entire selected matrix and Architecture & Publish")
    gate, get_checkout, get_shards, get_architecture, assemble, bind, publish = steps(unit, [
        "Require successful Unit producers", "Checkout", "Download Unit shard evidence", "Download architecture Unit evidence",
        "Verify and assemble Unit evidence", "Bind Unit evidence", "Upload Unit evidence",
    ])
    command(gate, 'test "$UNIT_SHARD_RESULT" = success && test "$ARCHITECTURE_RESULT" = success', env={
        "UNIT_SHARD_RESULT": "${{ needs.unit-shards.result }}",
        "ARCHITECTURE_RESULT": "${{ needs.architecture.result }}",
    })
    action(get_checkout, checkout, {"persist-credentials": False})
    action(get_shards, download, {"pattern": artifact + "-*", "path": "TestResults/unit-shards"})
    action(get_architecture, download, {"name": architecture_unit_artifact, "path": "TestResults/architecture-unit"})
    command(assemble, "./scripts/ci:full-unit assemble TestResults/unit-shards TestResults/architecture-unit TestResults/unit")
    command(bind, "./scripts/ci:artifact-provenance unit-test-evidence unit TestResults/unit")
    action(publish, upload, {"name": artifact, "path": "TestResults/unit/", **upload_inputs})

    require(architecture.keys() == common and architecture["name"] == "Architecture & Publish"
            and architecture["needs"] == "changes" and architecture["runs-on"] == qualification_runner
            and architecture["if"] == f"{same_repo} && (needs.changes.outputs.mode == 'full' || {advisory_shards})",
            "Architecture & Publish must provide Unit evidence for full qualification")
    (get_checkout, setup, build, run, _, _, _, bind, unit_upload, coverage_upload, publish_upload) = steps(architecture, [
        "Checkout", "Setup .NET from global.json", "Restore and build Release", "Validate architecture unit contracts",
        "Validate architecture graph and publish outputs", "Create retained publish manifests",
        "Limit retained Integration dumps", "Bind architecture and publish evidence", "Upload architecture unit evidence",
        "Upload architecture coverage", "Upload publish evidence",
    ])
    action(get_checkout, checkout, {"persist-credentials": False})
    action(setup, "actions/setup-dotnet@", {"global-json-file": "global.json"})
    command(build, "dotnet restore HVO.SkyMonitor.v9.slnx\n"
            "dotnet clean HVO.SkyMonitor.v9.slnx --configuration Release\n"
            "dotnet build HVO.SkyMonitor.v9.slnx --no-restore --configuration Release\n")
    command(run, "./scripts/ci:full-unit architecture-unit-run TestResults/architecture-unit",
            env={"DOCKER_HOST": FULL_UNIT["DOCKER_DISABLED"]})
    command(bind, "./scripts/ci:artifact-provenance architecture-unit-evidence architecture TestResults/architecture-unit\n"
            "./scripts/ci:artifact-provenance architecture-test-evidence architecture TestResults/architecture\n"
            "./scripts/ci:artifact-provenance publish-evidence architecture TestResults/publish\n", **{"if": "always()"})
    action(unit_upload, upload, {"name": architecture_unit_artifact, "path": "TestResults/architecture-unit/", **upload_inputs},
           **{"if": "always()"})
    action(coverage_upload, upload, {"name": "architecture-test-evidence", "path": "TestResults/architecture/", **upload_inputs},
           **{"if": "always()"})
    action(publish_upload, upload, {
        "name": "publish-evidence",
        "path": "TestResults/publish/*.sha256\n"
                "TestResults/publish/summary.txt\n"
                "TestResults/publish/*capabilities.json\n"
                "TestResults/publish/ci-artifact-provenance.json\n",
        **upload_inputs,
    }, **{"if": "always()"})

    integration_matrix = jobs["integration-shards"]
    integration = jobs["integration"]
    integration_artifact = "integration-test-evidence"
    integration_env = {"INTEGRATION_SHARD": "${{ matrix.shard }}"}
    require(integration_matrix.keys() == (common - {"name"}) | {"strategy", "env"}
            and integration_matrix["needs"] == "changes"
            and integration_matrix["if"] == f"{same_repo} && ({shard_selection})"
            and integration_matrix["timeout-minutes"] == 35
            and integration_matrix["runs-on"] == qualification_runner
            and integration_matrix["env"] == integration_env, "unexpected Integration shard execution context")
    require(integration_matrix["strategy"] == {"fail-fast": False, "matrix": {
        "shard": list(FULL_UNIT["INTEGRATION_SHARDS"]),
    }}, "Integration shard matrix differs from the complete partition")
    (deadline, get_checkout, setup, scratch, build, sandbox, browser, run, bound, bind, publish,
     cleanup) = steps(integration_matrix, [
        "Set Integration shard deadline", "Checkout", "Setup .NET from global.json", "Isolate Integration scratch and browser cache",
        "Restore and build shard projects", "Provision required script sandbox qualification",
        "Install pinned Playwright Chromium", "Run Integration shard with hang diagnostics", "Limit retained Integration dumps",
        "Bind Integration shard evidence", "Upload Integration shard evidence", "Remove Integration scratch",
    ])
    command(deadline, 'now=$(date +%s)\n'
            'printf \'INTEGRATION_DEADLINE_EPOCH=%s\\n\' "$((now + 30 * 60))" >> "$GITHUB_ENV"\n')
    action(get_checkout, checkout, {"persist-credentials": False})
    action(setup, "actions/setup-dotnet@", {"global-json-file": "global.json"})
    command(scratch, "./scripts/ci:integration-scratch create")
    command(build, './scripts/ci:full-unit integration-build "$INTEGRATION_SHARD"')
    command(sandbox, "./scripts/ci:script-sandbox --verify || ./scripts/ci:script-sandbox --provision",
            **{"if": "matrix.shard == 'cameraagent-sandbox'"})
    command(browser, "pwsh tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/bin/Release/net10.0/playwright.ps1 install --only-shell chromium",
            **{"if": "matrix.shard == 'cameraagent-standalone'"})
    command(run, 'now=$(date +%s)\n'
            'remaining=$((INTEGRATION_DEADLINE_EPOCH - now - 30))\n'
            'if (( remaining <= 0 )); then\n'
            "  printf 'Integration shard deadline exhausted during setup.\\n' >&2\n"
            '  exit 1\n'
            'fi\n'
            'if (( remaining > 25 * 60 )); then\n'
            '  remaining=$((25 * 60))\n'
            'fi\n'
            'timeout --signal=TERM --kill-after=30s "${remaining}s" '
            './scripts/ci:full-unit integration-run "$INTEGRATION_SHARD" TestResults/integration-shard\n')
    command(bound, "./scripts/ci:full-unit bound-dumps TestResults/integration-shard", **{"if": "always()"})
    command(bind, './scripts/ci:artifact-provenance "integration-test-evidence-$INTEGRATION_SHARD" integration-shards TestResults/integration-shard',
            **{"if": "always()"})
    action(publish, upload, {"name": integration_artifact + "-${{ matrix.shard }}", "path": "TestResults/integration-shard/", **upload_inputs},
           **{"if": "always()"})
    command(cleanup, "./scripts/ci:integration-scratch remove", **{"if": "always()"})

    require(integration.keys() == common and integration["name"] == "Integration Tests"
            and integration["timeout-minutes"] == 35 and integration["needs"] == ["changes", "integration-shards"]
            and integration["if"] == aggregate_selection, "Integration Tests must gate the entire selected matrix")
    gate, get_checkout, get_shards, assemble, bind, publish = steps(integration, [
        "Require successful Integration shards", "Checkout", "Download Integration shard evidence",
        "Verify and assemble Integration evidence", "Bind Integration evidence", "Upload Integration evidence",
    ])
    command(gate, 'test "$INTEGRATION_SHARD_RESULT" = success',
            env={"INTEGRATION_SHARD_RESULT": "${{ needs.integration-shards.result }}"})
    action(get_checkout, checkout, {"persist-credentials": False})
    action(get_shards, download, {"pattern": integration_artifact + "-*", "path": "TestResults/integration-shards"})
    command(assemble, "./scripts/ci:full-unit integration-assemble TestResults/integration-shards TestResults/integration")
    command(bind, "./scripts/ci:artifact-provenance integration-test-evidence integration TestResults/integration")
    action(publish, upload, {"name": integration_artifact, "path": "TestResults/integration/", **upload_inputs})

    for job, count in {"architecture": 1, "shared-libraries": 1, "cameraagent-component": 3}.items():
        commands = [line for step in jobs[job]["steps"] for line in step.get("run", "").splitlines()
                    if "dotnet test " in line and ('--filter "$INTEGRATION_FILTER"' in line
                                                   or '--filter "TestCategory=Integration&' in line)]
        require(len(commands) == count, f"{job}: integration test invocation missing")
        for line in commands:
            require(re.search(r" --blame-hang --blame-hang-timeout (?:[1-9]|10)m --blame-hang-dump-type mini(?: |$)", line),
                    f"{job}: Integration invocation must retain mini-dump hang protection")

    require({"changes", "unit", "integration", "architecture"} == set(coverage["needs"])
            and coverage["if"] == f"{same_repo} && ({complete})",
            "Coverage must depend on Unit Tests, Integration Tests and Architecture & Publish")
    coverage_steps = {step["name"]: step for step in coverage["steps"]}
    action(coverage_steps["Download Unit evidence"], download, {"name": artifact, "path": "TestResults/unit"})
    action(coverage_steps["Download Integration evidence"], download,
           {"name": integration_artifact, "path": "TestResults/integration"})
    action(coverage_steps["Download architecture evidence"], download,
           {"name": "architecture-test-evidence", "path": "TestResults/architecture"})
    command(coverage_steps["Enforce exact-path coverage baseline"],
            './scripts/ci:full-unit coverage TestResults/unit TestResults/integration TestResults/architecture coverage-report\n'
            './scripts/coverage:enforce --merged coverage-report/Cobertura.xml\n'
            'cat coverage-report/SummaryGithub.md >> "$GITHUB_STEP_SUMMARY"\n')

    require(required["name"] == "Required CI" and required["if"] == "always() && !inputs.advisory"
            and {"unit-shards", "unit", "integration-shards", "integration", "architecture", "coverage"} <= set(required["needs"]),
            "Required CI must depend on both matrices, their aggregates, Architecture & Publish and Coverage")
    gate = next(step for step in required["steps"] if step["name"] == "Require every current-head gate")
    for job in ("unit-shards", "unit", "integration-shards", "integration", "architecture", "coverage"):
        result = re.escape(f"{job}=${{{{ needs.{job}.result }}}}")
        require(re.search(rf"(?:^|\s){result}(?:\s|$)", gate["env"]["RESULTS"]),
                f"Required CI must evaluate the {job} result")
    require(gate["run"] == './scripts/ci:require "$EVENT_NAME" "$PLAN" "$RESULTS"',
            "Required CI must evaluate all current-head results")


if __name__ == "__main__":
    try:
        workflow, tests_root = map(Path, sys.argv[1:])
        shards, _ = FULL_UNIT["shard_plan"](tests_root)
        validate(yaml.load(workflow.read_text(), Loader=WorkflowLoader), shards)
    except (AttributeError, KeyError, OSError, StopIteration, TypeError, ValueError, yaml.YAMLError) as error:
        sys.exit(f"Unit selection: {error}")
