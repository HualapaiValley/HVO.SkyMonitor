"""Exercise the observability contract with the checkout and isolated mutations."""

import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts/lib"))
import cameraagent_observability_contract as contract


VERIFY = ROOT / "scripts/verify:cameraagent-observability"
COMMON = Path("src/HVO.SkyMonitor.CameraAgent.Common")
INGRESS = COMMON / "RawIngress/RawIngressTelemetry.cs"
LANES = COMMON / "Capture/Distribution/CaptureLaneTelemetry.cs"
PROCESSING = COMMON / "Capture/Processing/CaptureProcessingTelemetry.cs"
WORKLOAD = COMMON / "Diagnostics/CameraAgentWorkloadTelemetry.cs"
RULES = contract.ASSETS / "cameraagent.rules.yml"
RULE_TESTS = contract.ASSETS / "cameraagent.rules.test.yml"
SCRAPE = contract.ASSETS / "prometheus.yml"
DASHBOARD = contract.ASSETS / "dashboard.json"
DASHBOARD_METRIC = "dotnet_process_cpu_time_seconds_total"


class CheckoutTests(unittest.TestCase):
    def test_default_root_and_human_output_from_another_directory(self):
        with tempfile.TemporaryDirectory() as directory:
            result = subprocess.run([VERIFY], cwd=directory, capture_output=True, text=True, check=True)
        self.assertIn("CameraAgent observability contract passed", result.stdout)
        self.assertEqual("", result.stderr)

    def test_real_checkout_counts_in_json(self):
        result = subprocess.run([VERIFY, "--json"], capture_output=True, text=True, check=True)
        document = json.loads(result.stdout)
        self.assertTrue(document["ok"])
        counts = document["counts"]
        self.assertEqual(4, counts["assets"])
        self.assertGreater(counts["source_instruments"], counts["referenced_series"])
        self.assertGreaterEqual(counts["alert_test_cases"], counts["alert_rules"])
        self.assertGreaterEqual(counts["dashboard_queries"], counts["dashboard_panels"])
        self.assertEqual("", result.stderr)


class MutationTests(unittest.TestCase):
    def setUp(self):
        self.temp = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.root = self.temp / "repo"
        for relative in (INGRESS, LANES, PROCESSING, WORKLOAD, contract.VIEWS):
            target = self.root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, target)
        shutil.copytree(ROOT / contract.ASSETS, self.root / contract.ASSETS)

    def edit(self, relative, old, new):
        path = self.root / relative
        text = path.read_text(encoding="utf-8")
        self.assertIn(old, text)
        path.write_text(text.replace(old, new, 1), encoding="utf-8")

    def write_dashboard_query(self, expression, **properties):
        path = self.root / DASHBOARD
        document = json.loads(path.read_text(encoding="utf-8"))
        document["panels"][0]["targets"][0].update(expr=expression, **properties)
        path.write_text(json.dumps(document), encoding="utf-8")

    def rejects(self, diagnostic):
        with self.assertRaisesRegex(contract.ContractError, diagnostic):
            contract.verify(self.root)

    def test_isolated_checkout_passes_with_explicit_root(self):
        result = subprocess.run([VERIFY, "--repo-root", self.root, "--json"],
                                cwd=self.temp, capture_output=True, text=True, check=True)
        document = json.loads(result.stdout)
        self.assertTrue(document["ok"])
        self.assertEqual(4, document["counts"]["assets"])
        self.assertEqual("", result.stderr)

    def test_renamed_source_instrument_invalidates_alert(self):
        self.edit(INGRESS, '"camera_agent.ingress.accepting"', '"camera_agent.ingress.readiness"')
        self.rejects(r"cameraagent\.rules\.yml.*unknown metric 'camera_agent_ingress_accepting'")

    def test_commented_out_declaration_does_not_supply_an_instrument(self):
        self.edit(INGRESS, '_meter.CreateObservableGauge("camera_agent.ingress.accepting"',
                  '// _meter.CreateObservableGauge("camera_agent.ingress.accepting"')
        self.rejects(r"unknown metric 'camera_agent_ingress_accepting'")

    def test_changed_histogram_unit_invalidates_exported_bucket_name(self):
        self.edit(WORKLOAD, '("camera_agent.workload.duration", "s")',
                  '("camera_agent.workload.duration", "ms")')
        self.rejects(r"unknown metric 'camera_agent_workload_duration_seconds_bucket'")

    def test_tag_key_removed_from_source_is_unavailable_to_dashboard(self):
        self.edit(LANES, '{ "lane", lane }', '{ "lane_alias", lane }')
        self.rejects(r"dashboard\.json.*unknown label\(s\): lane")

    def test_tag_removed_from_export_view_is_unavailable_to_dashboard(self):
        self.edit(contract.VIEWS, 'Camera + "CaptureLanes" => ["lane",', 'Camera + "CaptureLanes" => [')
        self.rejects(r"dashboard\.json.*unknown label\(s\): lane")

    def test_other_meter_cannot_supply_a_removed_view_key(self):
        self.edit(contract.VIEWS, 'Camera + "CaptureLanes" => ["lane",', 'Camera + "CaptureLanes" => [')
        self.edit(contract.VIEWS, 'Camera + "Capture" => ["mode"]', 'Camera + "Capture" => ["mode", "lane"]')
        self.rejects(r"dashboard\.json.*unknown label\(s\): lane")

    def test_http_status_label_is_checked_against_the_configured_view(self):
        self.edit(contract.VIEWS, '=> ["http.response.status_code"]', '=> []')
        self.rejects(r"dashboard\.json.*unknown label\(s\): http_response_status_code")

    def test_sensitive_label_keys_are_rejected_in_selectors(self):
        for label in ("job_id", "artifact_id", "file_path", "sql", "timestamp", "user_id",
                      "correlation_id", "JobId", "db_sql_text", "storage_object_key", "http_url_path"):
            with self.subTest(label=label):
                self.write_dashboard_query(f'{DASHBOARD_METRIC}{{{label}="synthetic"}}')
                self.rejects(rf"dashboard\.json.*forbidden high-cardinality label '{label}'")

    def test_sensitive_label_in_grouping_and_legend(self):
        for expression, legend in (
            (f"sum by (job_id) ({DASHBOARD_METRIC})", "{{instance}}"),
            (DASHBOARD_METRIC, "{{ job_id }}"),
        ):
            with self.subTest(expression=expression, legend=legend):
                self.write_dashboard_query(expression, legendFormat=legend)
                self.rejects(r"forbidden high-cardinality label 'job_id'")

    def test_sensitive_label_arguments_are_rejected(self):
        for expression in (
            f'count_values("timestamp", {DASHBOARD_METRIC})',
            f'label_replace({DASHBOARD_METRIC}, "file_path", "$1", "instance", "(.*)")',
            f'label_join({DASHBOARD_METRIC}, "combined", "-", "instance", "user_id")',
        ):
            with self.subTest(expression=expression):
                self.write_dashboard_query(expression)
                self.rejects(r"forbidden high-cardinality label")

    def test_sensitive_label_in_source_producer(self):
        self.edit(INGRESS, 'new("root", "primary")', 'new("job.id", "synthetic")')
        self.rejects(r"RawIngressTelemetry\.cs.*forbidden high-cardinality label 'job\.id'")

    def test_sensitive_label_in_metric_view(self):
        self.edit(contract.VIEWS, '["lane", "required"', '["lane", "artifact.id", "required"')
        self.rejects(r"SkyMonitorMetricViews\.cs.*forbidden high-cardinality label 'artifact\.id'")

    def test_sensitive_label_in_rule_labels(self):
        self.edit(RULES, "        for: 2m", "        for: 2m\n        labels:\n          file_path: synthetic")
        self.rejects(r"cameraagent\.rules\.yml.*forbidden high-cardinality label 'file_path'")

    def test_sensitive_label_in_test_samples(self):
        self.edit(RULE_TESTS, 'up{job="cameraagent",instance="camera"}',
                  'up{job="cameraagent",instance="camera",user_id="synthetic"}')
        self.rejects(r"cameraagent\.rules\.test\.yml.*forbidden high-cardinality label 'user_id'")

    def test_sensitive_label_in_static_scrape_labels(self):
        self.edit(SCRAPE, "      - targets: ['cameraagent.example.invalid:443']",
                  "      - targets: ['cameraagent.example.invalid:443']\n"
                  "        labels:\n          correlation_id: synthetic")
        self.rejects(r"prometheus\.yml.*forbidden high-cardinality label 'correlation_id'")

    def test_sensitive_label_created_by_relabeling(self):
        self.edit(SCRAPE, "    sample_limit: 16000", "    sample_limit: 16000\n"
                  "    metric_relabel_configs:\n      - target_label: sql")
        self.rejects(r"prometheus\.yml.*forbidden high-cardinality label 'sql'")

    def test_label_like_text_inside_a_matcher_value_is_not_a_label(self):
        self.write_dashboard_query(f'{DASHBOARD_METRIC}{{instance=~"job_id|camera"}}')
        contract.verify(self.root)

    def test_global_scrape_interval_bounds(self):
        for interval in ("15s", "30s", "15000ms", "14s", "31s", "1m"):
            with self.subTest(interval=interval):
                path = self.root / SCRAPE
                original = (ROOT / SCRAPE).read_text(encoding="utf-8")
                path.write_text(original.replace("scrape_interval: 30s", f"scrape_interval: {interval}"),
                                encoding="utf-8")
                if interval in {"15s", "30s", "15000ms"}:
                    contract.verify(self.root)
                else:
                    self.rejects(r"global\.scrape_interval.*15–30 seconds")

    def test_per_job_override_cannot_escape_scrape_interval_bounds(self):
        self.edit(SCRAPE, "  - job_name: cameraagent", "  - job_name: cameraagent\n    scrape_interval: 10s")
        self.rejects(r"job 'cameraagent' scrape_interval.*15–30 seconds")

    def test_oversized_scrape_interval_has_clean_cli_error(self):
        self.edit(SCRAPE, "scrape_interval: 30s", f"scrape_interval: {'9' * 5000}s")
        result = subprocess.run([VERIFY, "--repo-root", self.root, "--json"], capture_output=True, text=True)
        self.assertEqual(1, result.returncode)
        self.assertIn("duration is too large", json.loads(result.stdout)["error"])
        self.assertEqual("", result.stderr)

    def test_sample_limit_cannot_be_disabled(self):
        self.edit(SCRAPE, "sample_limit: 16000", "sample_limit: 0")
        self.rejects(r"prometheus\.yml.*sample_limit")

    def test_optional_host_job_with_the_documented_filter_is_accepted(self):
        path = self.root / SCRAPE
        text = path.read_text(encoding="utf-8")
        uncommented = re.sub(r"(?m)^  # ([- ].*)$", r"  \1", text)
        path.write_text(uncommented, encoding="utf-8")
        self.assertEqual(2, contract.verify(self.root)["scrape_jobs"])

    def test_broken_dashboard_json_has_clean_cli_error(self):
        (self.root / DASHBOARD).write_text('{"panels": [}', encoding="utf-8")
        for options in ([], ["--json"]):
            with self.subTest(options=options):
                result = subprocess.run([VERIFY, "--repo-root", self.root, *options],
                                        capture_output=True, text=True)
                self.assertEqual(1, result.returncode)
                self.assertNotIn("Traceback", result.stderr)
                if options:
                    self.assertFalse(json.loads(result.stdout)["ok"])
                    self.assertIn("dashboard.json", json.loads(result.stdout)["error"])
                    self.assertEqual("", result.stderr)
                else:
                    self.assertIn("dashboard.json", result.stderr)
                    self.assertEqual("", result.stdout)

    def test_duplicate_json_key_is_rejected(self):
        self.edit(DASHBOARD, '"panels":', '"panels": [],\n  "panels":')
        self.rejects(r"dashboard\.json.*duplicate key 'panels'")

    def test_unterminated_yaml_flow_list_is_rejected(self):
        self.edit(SCRAPE, "['cameraagent.example.invalid:443']", "['cameraagent.example.invalid:443'")
        self.rejects(r"prometheus\.yml:\d+: unterminated YAML scalar list")

    def test_broken_yaml_indentation_is_rejected(self):
        self.edit(RULES, "        for: 2m", "         for: 2m")
        self.rejects(r"cameraagent\.rules\.yml:\d+: unexpected YAML indentation")

    def test_duplicate_yaml_key_is_rejected(self):
        self.edit(SCRAPE, "  scrape_interval: 30s", "  scrape_interval: 30s\n  scrape_interval: 1m")
        self.rejects(r"prometheus\.yml:\d+: duplicate YAML key 'scrape_interval'")

    def test_missing_alert_test_coverage_is_rejected(self):
        path = self.root / RULE_TESTS
        text = path.read_text(encoding="utf-8")
        without_oom = text[:text.rindex("      - eval_time: 3m")]
        self.assertNotIn("alertname: CameraAgentContainerOom", without_oom)
        path.write_text(without_oom, encoding="utf-8")
        self.rejects(r"missing firing test coverage for CameraAgentContainerOom")

    def test_nonfiring_cases_alone_do_not_cover_an_alert(self):
        path = self.root / RULE_TESTS
        text = path.read_text(encoding="utf-8")
        text, replacements = re.subn(
            r"(?ms)(^        alertname: CameraAgentIngressNotAccepting\n).*?(?=^      - )", r"\1", text
        )
        self.assertEqual(1, replacements)
        path.write_text(text, encoding="utf-8")
        self.rejects(r"missing firing test coverage for CameraAgentIngressNotAccepting")

    def test_unknown_alert_name_in_test_is_rejected(self):
        self.edit(RULE_TESTS, "alertname: CameraAgentContainerOom", "alertname: CameraAgentContainerGone")
        self.rejects(r"CameraAgentContainerGone: test references an unknown alert")

    def test_alert_fixture_annotations_match_the_rule(self):
        self.edit(RULES, "The selected CameraAgent container recorded an OOM event.",
                  "CameraAgent container OOM event.")
        self.rejects(r"CameraAgentContainerOom.*expected annotation 'summary' differs")

    def test_alert_fixture_cannot_expect_an_unavailable_label(self):
        self.edit(RULE_TESTS, "              name: cameraagent", "              missing: cameraagent")
        self.rejects(r"CameraAgentContainerOom.*unknown label\(s\): missing")

    def test_dangling_dashboard_series_is_rejected_regardless_of_prefix(self):
        for name in ("missing", "dotnet_process_bad_total", "container_fake_total", "cameraagent:removed"):
            with self.subTest(name=name):
                self.write_dashboard_query(f"{DASHBOARD_METRIC} + {name}")
                self.rejects(rf"dashboard\.json.*unknown metric '{name}'")

    def test_literal_name_selector_is_checked(self):
        self.write_dashboard_query('{__name__="missing",job="cameraagent"}')
        self.rejects(r"dashboard\.json.*unknown metric 'missing'")

    def test_unbounded_name_selector_is_rejected(self):
        self.write_dashboard_query('{__name__=~"camera_agent_.*",job="cameraagent"}')
        self.rejects(r"expected a literal metric name")

    def test_recording_rule_without_a_source_series_is_rejected(self):
        self.edit(RULES, "container_cpu_cfs_periods_total", "container_cpu_cfs_missing_total")
        self.rejects(r"cameraagent\.rules\.yml.*unknown metric 'container_cpu_cfs_missing_total'")

    def test_recording_rule_cycle_is_rejected(self):
        self.edit(RULES, "expr: histogram_quantile", "expr: cameraagent:workload_seconds:p95_5m + histogram_quantile")
        self.rejects(r"cameraagent\.rules\.yml.*recording rule cycle")

    def test_nested_panel_queries_are_verified(self):
        path = self.root / DASHBOARD
        document = json.loads(path.read_text(encoding="utf-8"))
        document["panels"].append({"type": "row", "panels": [
            {"title": "Nested", "targets": [{"refId": "A", "expr": "cameraagent:missing"}]}
        ]})
        path.write_text(json.dumps(document), encoding="utf-8")
        self.rejects(r"dashboard\.json panel 'Nested'.*unknown metric 'cameraagent:missing'")

    def test_symlinked_asset_is_rejected_even_when_the_target_is_in_the_checkout(self):
        dashboard = self.root / DASHBOARD
        backup = dashboard.rename(dashboard.with_name("dashboard-copy.json"))
        dashboard.symlink_to(backup.name)
        self.rejects(r"dashboard\.json: symlinks are not allowed")

    def test_symlinked_asset_directory_is_rejected(self):
        assets = self.root / contract.ASSETS
        backup = assets.rename(self.temp / "assets")
        assets.symlink_to(backup, target_is_directory=True)
        self.rejects(r"prometheus\.yml: symlinks are not allowed")

    def test_symlinked_source_file_is_rejected(self):
        source = self.root / INGRESS
        backup = source.rename(self.temp / "ingress.cs")
        source.symlink_to(backup)
        self.rejects(r"RawIngressTelemetry\.cs: symlinks are not allowed")

    def test_symlinked_repo_root_is_rejected(self):
        alias = self.temp / "alias"
        alias.symlink_to(self.root, target_is_directory=True)
        with self.assertRaisesRegex(contract.ContractError, r"--repo-root: symlinks"):
            contract.verify(alias)

    def test_repo_root_parent_traversal_is_rejected(self):
        with self.assertRaisesRegex(contract.ContractError, r"--repo-root:.*parent traversal"):
            contract.verify(self.root / ".." / self.root.name)

    def test_rule_file_references_are_confined_in_both_yamls(self):
        for filename in (SCRAPE, RULE_TESTS):
            for reference in ("../cameraagent/cameraagent.rules.yml", "/tmp/cameraagent.rules.yml", "*.yml"):
                with self.subTest(filename=filename, reference=reference):
                    path = self.root / filename
                    original = (ROOT / filename).read_text(encoding="utf-8")
                    path.write_text(original.replace("- cameraagent.rules.yml", f"- '{reference}'"),
                                    encoding="utf-8")
                    self.rejects(r"rule_files must reference only the local")
                    path.write_text(original, encoding="utf-8")

    def test_source_exports_instrument_kinds_and_constant_names(self):
        (self.root / COMMON / "ProbeTelemetry.cs").write_text(
            '''using System.Diagnostics.Metrics;
            class ProbeTelemetry
            {
                const string Prefix = "camera_agent.probe.";
                static readonly Meter Meter = new("HVO.SkyMonitor.CameraAgent.Probe");
                void Create()
                {
                    Meter.CreateCounter<long>(name: Prefix + "writes", unit: "By");
                    Meter.CreateHistogram<double>(Prefix + "duration", "s");
                    Meter.CreateObservableGauge(Prefix + "age_seconds", () => 1, "s");
                    Meter.CreateObservableCounter(Prefix + "files", () => 1, "{file}");
                    Meter.CreateUpDownCounter<long>(Prefix + "queued", "{work}");
                    Meter.CreateObservableUpDownCounter(Prefix + "pending", () => 1);
                    // Meter.CreateCounter<long>("camera_agent.probe.false_positive");
                    var example = """Meter.CreateCounter<long>("camera_agent.probe.example");""";
                }
            }
            ''', encoding="utf-8"
        )
        catalog, _ = contract.build_catalog(self.root)
        self.assertEqual({
            "camera_agent_probe_writes_bytes_total",
            "camera_agent_probe_duration_seconds_bucket",
            "camera_agent_probe_duration_seconds_count",
            "camera_agent_probe_duration_seconds_sum",
            "camera_agent_probe_age_seconds",
            "camera_agent_probe_files_total",
            "camera_agent_probe_queued",
            "camera_agent_probe_pending",
        }, {name for name in catalog if name.startswith("camera_agent_probe_")})


if __name__ == "__main__":
    unittest.main()
