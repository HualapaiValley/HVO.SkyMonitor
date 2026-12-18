namespace HVO.SkyMonitor.Deployment.Cli.Tests;

internal static class BaselineCaptureProcessingSchema
{
    internal const string Sql = """
        -- Additional Schema-1 processing objects from the v0.10.0-beta.6 runtime.
        CREATE TABLE capture_processing_schema(
            schema_key INTEGER PRIMARY KEY CHECK(schema_key = 1),
            version INTEGER NOT NULL CHECK(version = 1)
        ) STRICT;

        CREATE UNIQUE INDEX ix_processing_graph_revisions_active
            ON processing_graph_revisions(lifecycle) WHERE lifecycle = 'Active';

        CREATE TABLE processing_graph_commands(
            idempotency_key TEXT PRIMARY KEY CHECK(length(idempotency_key) BETWEEN 1 AND 128),
            command_kind TEXT NOT NULL CHECK(length(command_kind) BETWEEN 1 AND 64),
            command_sha256 TEXT NOT NULL CHECK(length(command_sha256) = 64),
            actor TEXT NOT NULL CHECK(length(actor) BETWEEN 1 AND 128),
            reason TEXT NULL CHECK(reason IS NULL OR length(reason) BETWEEN 1 AND 256),
            result_reference TEXT NOT NULL CHECK(length(result_reference) BETWEEN 1 AND 128),
            completed_unix_ms INTEGER NOT NULL
        ) STRICT;

        CREATE TABLE processing_graph_delivery_proposals(
            proposal_id TEXT PRIMARY KEY CHECK(length(proposal_id) = 32),
            catalog_revision_id TEXT NOT NULL CHECK(length(catalog_revision_id) = 32),
            assignment_id TEXT NOT NULL CHECK(length(assignment_id) = 32),
            registration_id TEXT NOT NULL CHECK(length(registration_id) = 32),
            installation_id TEXT NOT NULL CHECK(length(installation_id) = 32),
            installation_public_id TEXT NOT NULL CHECK(length(installation_public_id) = 32),
            expected_active_revision_id TEXT NULL CHECK(expected_active_revision_id IS NULL OR length(expected_active_revision_id) = 64),
            capability_snapshot_sha256 TEXT NOT NULL CHECK(length(capability_snapshot_sha256) = 64),
            definition_identity_sha256 TEXT NOT NULL CHECK(length(definition_identity_sha256) = 64),
            shared_plan_identity_sha256 TEXT NOT NULL CHECK(length(shared_plan_identity_sha256) = 64),
            definition_json BLOB NOT NULL CHECK(length(definition_json) BETWEEN 2 AND 2097152),
            issued_unix_ms INTEGER NOT NULL,
            expires_unix_ms INTEGER NOT NULL CHECK(expires_unix_ms > issued_unix_ms),
            disposition TEXT NOT NULL CHECK(disposition IN ('Pending', 'Accepted', 'Rejected', 'Expired', 'Superseded')),
            disposition_reason TEXT NULL CHECK(disposition_reason IS NULL OR length(disposition_reason) BETWEEN 1 AND 128),
            local_revision_id TEXT NULL CHECK(local_revision_id IS NULL OR length(local_revision_id) = 64),
            local_plan_identity_sha256 TEXT NULL CHECK(local_plan_identity_sha256 IS NULL OR length(local_plan_identity_sha256) = 64),
            received_unix_ms INTEGER NOT NULL,
            settled_unix_ms INTEGER NULL,
            FOREIGN KEY(local_revision_id) REFERENCES processing_graph_revisions(revision_id)
        ) STRICT;

        CREATE TABLE processing_graph_delivery_facts(
            fact_id TEXT PRIMARY KEY CHECK(length(fact_id) = 32),
            proposal_id TEXT NOT NULL CHECK(length(proposal_id) = 32),
            fact_kind TEXT NOT NULL CHECK(fact_kind IN ('Accepted', 'Rejected', 'Activated', 'RolledBack', 'Expired')),
            occurred_unix_ms INTEGER NOT NULL,
            local_revision_id TEXT NULL CHECK(local_revision_id IS NULL OR length(local_revision_id) = 64),
            definition_identity_sha256 TEXT NULL CHECK(definition_identity_sha256 IS NULL OR length(definition_identity_sha256) = 64),
            shared_plan_identity_sha256 TEXT NULL CHECK(shared_plan_identity_sha256 IS NULL OR length(shared_plan_identity_sha256) = 64),
            local_plan_identity_sha256 TEXT NULL CHECK(local_plan_identity_sha256 IS NULL OR length(local_plan_identity_sha256) = 64),
            reason_code TEXT NULL CHECK(reason_code IS NULL OR length(reason_code) BETWEEN 1 AND 128),
            delivery_state TEXT NOT NULL CHECK(delivery_state IN ('Pending', 'Acknowledged', 'Rejected')),
            attempt_count INTEGER NOT NULL CHECK(attempt_count >= 0),
            next_attempt_unix_ms INTEGER NOT NULL,
            acknowledged_unix_ms INTEGER NULL,
            last_reason_code TEXT NULL CHECK(last_reason_code IS NULL OR length(last_reason_code) BETWEEN 1 AND 128),
            FOREIGN KEY(proposal_id) REFERENCES processing_graph_delivery_proposals(proposal_id)
        ) STRICT;

        CREATE TABLE processing_executions(
            execution_id TEXT PRIMARY KEY CHECK(length(execution_id) = 32),
            execution_class TEXT NOT NULL CHECK(execution_class IN ('Live', 'Replay')),
            status TEXT NOT NULL CHECK(status IN ('Pending', 'Running', 'Completed', 'Failed', 'Cancelled', 'Expired')),
            capture_id TEXT NOT NULL CHECK(length(capture_id) = 32),
            primary_artifact_id TEXT NOT NULL CHECK(length(primary_artifact_id) = 32),
            graph_revision_id TEXT NOT NULL CHECK(length(graph_revision_id) = 64),
            definition_identity_sha256 TEXT NOT NULL CHECK(length(definition_identity_sha256) = 64),
            shared_plan_identity_sha256 TEXT NOT NULL CHECK(length(shared_plan_identity_sha256) = 64),
            local_plan_identity_sha256 TEXT NOT NULL CHECK(length(local_plan_identity_sha256) = 64),
            frozen_plan_json BLOB NOT NULL CHECK(length(frozen_plan_json) BETWEEN 2 AND 2097152),
            configuration_json BLOB NOT NULL CHECK(length(configuration_json) BETWEEN 2 AND 2097152),
            trigger_kind TEXT NOT NULL CHECK(length(trigger_kind) BETWEEN 1 AND 64),
            trigger_reference TEXT NULL CHECK(trigger_reference IS NULL OR length(trigger_reference) BETWEEN 1 AND 128),
            priority INTEGER NOT NULL CHECK(priority BETWEEN -1000 AND 1000),
            payload_bytes INTEGER NOT NULL CHECK(payload_bytes >= 0),
            accepted_unix_ms INTEGER NOT NULL,
            available_unix_ms INTEGER NOT NULL,
            deadline_unix_ms INTEGER NOT NULL,
            maximum_age_unix_ms INTEGER NOT NULL,
            started_unix_ms INTEGER NULL,
            completed_unix_ms INTEGER NULL,
            failure_reason TEXT NULL CHECK(failure_reason IS NULL OR length(failure_reason) BETWEEN 1 AND 128),
            cancellation_requested INTEGER NOT NULL DEFAULT 0 CHECK(cancellation_requested IN (0, 1)),
            attempt_count INTEGER NOT NULL DEFAULT 0 CHECK(attempt_count >= 0),
            allow_automatic_publication INTEGER NOT NULL CHECK(allow_automatic_publication IN (0, 1)),
            FOREIGN KEY(graph_revision_id) REFERENCES processing_graph_revisions(revision_id),
            UNIQUE(execution_class, capture_id, graph_revision_id, trigger_kind, trigger_reference)
        ) STRICT;

        CREATE TABLE processing_execution_nodes(
            execution_id TEXT NOT NULL CHECK(length(execution_id) = 32),
            node_id TEXT NOT NULL CHECK(length(node_id) BETWEEN 1 AND 128),
            required INTEGER NOT NULL CHECK(required IN (0, 1)),
            plan_sha256 TEXT NOT NULL CHECK(length(plan_sha256) = 64),
            shared_plan_node_identity_sha256 TEXT NOT NULL CHECK(length(shared_plan_node_identity_sha256) = 64),
            dependencies_json TEXT NOT NULL,
            inputs_json TEXT NOT NULL,
            outputs_json TEXT NOT NULL,
            window_json TEXT NULL,
            status TEXT NOT NULL CHECK(status IN ('Pending', 'Running', 'Completed', 'Skipped', 'RetryableFailure', 'TerminalFailure')),
            reason TEXT NULL CHECK(reason IS NULL OR length(reason) BETWEEN 1 AND 128),
            attempt_count INTEGER NOT NULL DEFAULT 0 CHECK(attempt_count >= 0),
            started_unix_ms INTEGER NULL,
            completed_unix_ms INTEGER NULL,
            PRIMARY KEY(execution_id, node_id),
            FOREIGN KEY(execution_id) REFERENCES processing_executions(execution_id) ON DELETE CASCADE
        ) STRICT;

        CREATE TABLE processing_execution_manifest_counts(
            execution_id TEXT NOT NULL,
            ledger_kind TEXT NOT NULL CHECK(ledger_kind IN ('Inputs', 'Outputs')),
            node_id TEXT NOT NULL CHECK(length(node_id) BETWEEN 0 AND 128),
            evidence_count INTEGER NULL,
            evidence_status TEXT NOT NULL CHECK(evidence_status IN ('Recorded', 'Corrupt', 'ExceedsBounds')),
            PRIMARY KEY(execution_id, ledger_kind, node_id),
            FOREIGN KEY(execution_id) REFERENCES processing_executions(execution_id) ON DELETE CASCADE,
            CHECK((node_id = '' AND evidence_count IS NULL) OR
                  (node_id <> '' AND evidence_status = 'Recorded' AND evidence_count IS NOT NULL AND evidence_count >= 0 AND
                   ((ledger_kind = 'Inputs' AND evidence_count <= 512) OR (ledger_kind = 'Outputs' AND evidence_count <= 128))))
        ) STRICT;

        CREATE TABLE processing_node_attempts(
            execution_id TEXT NOT NULL CHECK(length(execution_id) = 32),
            node_id TEXT NOT NULL CHECK(length(node_id) BETWEEN 1 AND 128),
            attempt_number INTEGER NOT NULL CHECK(attempt_number > 0),
            lease_owner TEXT NOT NULL CHECK(length(lease_owner) BETWEEN 1 AND 128),
            lease_token TEXT NOT NULL CHECK(length(lease_token) BETWEEN 1 AND 128),
            started_unix_ms INTEGER NOT NULL,
            completed_unix_ms INTEGER NULL,
            status TEXT NOT NULL CHECK(status IN ('Running', 'Completed', 'Skipped', 'RetryableFailure', 'TerminalFailure', 'Interrupted')),
            outcome TEXT NULL CHECK(outcome IS NULL OR outcome IN ('Produced', 'Skipped', 'RetryableFailure', 'TerminalFailure')),
            reason TEXT NULL CHECK(reason IS NULL OR length(reason) BETWEEN 1 AND 128),
            duration_ticks INTEGER NULL CHECK(duration_ticks IS NULL OR duration_ticks >= 0),
            execution_route TEXT NOT NULL DEFAULT 'Unknown' CHECK(execution_route IN ('Unknown', 'InProcess', 'LocalRunner')),
            PRIMARY KEY(execution_id, node_id, attempt_number),
            FOREIGN KEY(execution_id, node_id) REFERENCES processing_execution_nodes(execution_id, node_id) ON DELETE CASCADE
        ) STRICT;

        CREATE TABLE processing_execution_inputs(
            execution_id TEXT NOT NULL CHECK(length(execution_id) = 32),
            node_id TEXT NOT NULL CHECK(length(node_id) BETWEEN 1 AND 128),
            input_ordinal INTEGER NOT NULL CHECK(input_ordinal >= 0 AND input_ordinal < 512),
            window_position INTEGER NOT NULL,
            capture_id TEXT NOT NULL CHECK(length(capture_id) = 32),
            artifact_id TEXT NOT NULL CHECK(length(artifact_id) = 32),
            descriptor_sha256 TEXT NOT NULL CHECK(length(descriptor_sha256) = 64),
            payload_sha256 TEXT NOT NULL CHECK(length(payload_sha256) = 64),
            selected_flag INTEGER NOT NULL CHECK(selected_flag IN (0, 1)),
            PRIMARY KEY(execution_id, node_id, input_ordinal),
            FOREIGN KEY(execution_id) REFERENCES processing_executions(execution_id) ON DELETE CASCADE
        ) STRICT;

        CREATE TABLE processing_execution_input_pins(
            execution_id TEXT NOT NULL CHECK(length(execution_id) = 32),
            raw_capture_row_id INTEGER NOT NULL,
            artifact_id TEXT NOT NULL CHECK(length(artifact_id) = 32),
            released_flag INTEGER NOT NULL DEFAULT 0 CHECK(released_flag IN (0, 1)),
            released_unix_ms INTEGER NULL,
            PRIMARY KEY(execution_id, artifact_id),
            FOREIGN KEY(execution_id) REFERENCES processing_executions(execution_id) ON DELETE CASCADE,
            FOREIGN KEY(raw_capture_row_id) REFERENCES raw_captures(raw_capture_row_id)
        ) STRICT;

        CREATE TABLE processing_execution_output_input_pins(
            execution_id TEXT NOT NULL CHECK(length(execution_id) = 32),
            node_id TEXT NOT NULL CHECK(length(node_id) BETWEEN 1 AND 128),
            input_ordinal INTEGER NOT NULL CHECK(input_ordinal >= 0 AND input_ordinal < 512),
            window_position INTEGER NOT NULL,
            output_identity_sha256 TEXT NOT NULL CHECK(length(output_identity_sha256) = 64),
            released_flag INTEGER NOT NULL DEFAULT 0 CHECK(released_flag IN (0, 1)),
            released_unix_ms INTEGER NULL,
            PRIMARY KEY(execution_id, node_id, input_ordinal),
            UNIQUE(execution_id, node_id, output_identity_sha256),
            FOREIGN KEY(execution_id, node_id) REFERENCES processing_execution_nodes(execution_id, node_id) ON DELETE CASCADE,
            FOREIGN KEY(output_identity_sha256) REFERENCES processing_outputs(output_identity_sha256) ON DELETE CASCADE
        ) STRICT;

        CREATE TABLE processing_execution_outputs(
            execution_id TEXT NOT NULL CHECK(length(execution_id) = 32),
            node_id TEXT NOT NULL CHECK(length(node_id) BETWEEN 1 AND 128),
            output_ordinal INTEGER NOT NULL CHECK(output_ordinal >= 0 AND output_ordinal < 128),
            output_identity_sha256 TEXT NOT NULL CHECK(length(output_identity_sha256) = 64),
            published_flag INTEGER NOT NULL CHECK(published_flag IN (0, 1)),
            PRIMARY KEY(execution_id, node_id, output_ordinal),
            UNIQUE(execution_id, output_identity_sha256),
            FOREIGN KEY(execution_id, node_id) REFERENCES processing_execution_nodes(execution_id, node_id) ON DELETE CASCADE,
            FOREIGN KEY(output_identity_sha256) REFERENCES processing_outputs(output_identity_sha256)
                ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
        ) STRICT;

        CREATE TABLE processing_replay_work(
            work_id INTEGER PRIMARY KEY AUTOINCREMENT,
            execution_id TEXT NOT NULL UNIQUE CHECK(length(execution_id) = 32),
            state TEXT NOT NULL CHECK(state IN ('Pending', 'Leased', 'RetryWait', 'Completed', 'Failed', 'Cancelled', 'Expired')),
            priority INTEGER NOT NULL CHECK(priority BETWEEN -1000 AND 1000),
            available_unix_ms INTEGER NOT NULL,
            lease_token TEXT NULL,
            lease_owner TEXT NULL,
            lease_expires_unix_ms INTEGER NULL,
            claim_count INTEGER NOT NULL DEFAULT 0 CHECK(claim_count >= 0),
            updated_unix_ms INTEGER NOT NULL,
            FOREIGN KEY(execution_id) REFERENCES processing_executions(execution_id) ON DELETE CASCADE
        ) STRICT;

        CREATE TABLE processing_nodes(
            capture_id TEXT NOT NULL,
            node_id TEXT NOT NULL,
            required INTEGER NOT NULL CHECK(required IN (0, 1)),
            dependencies_json TEXT NOT NULL,
            recipe_name TEXT NULL,
            output_role TEXT NULL,
            output_variant TEXT NULL,
            plan_sha256 TEXT NOT NULL CHECK(length(plan_sha256) = 64),
            status TEXT NOT NULL CHECK(status IN ('Completed', 'Skipped', 'RetryableFailure', 'TerminalFailure')),
            reason TEXT NULL,
            attempt INTEGER NOT NULL,
            input_evidence_version INTEGER NULL CHECK(input_evidence_version IS NULL OR input_evidence_version = 1),
            processing_profile_identity_sha256 TEXT NULL CHECK(processing_profile_identity_sha256 IS NULL OR length(processing_profile_identity_sha256) = 64),
            started_unix_ms INTEGER NULL,
            completed_unix_ms INTEGER NOT NULL,
            duration_ticks INTEGER NULL CHECK(duration_ticks IS NULL OR duration_ticks >= 0),
            outcome TEXT NULL CHECK(outcome IS NULL OR outcome IN ('Produced', 'Skipped', 'RetryableFailure', 'TerminalFailure')),
            PRIMARY KEY(capture_id, node_id)
        ) STRICT;

        CREATE TABLE processing_node_inputs(
            capture_id TEXT NOT NULL,
            node_id TEXT NOT NULL,
            input_ordinal INTEGER NOT NULL CHECK(input_ordinal >= 0 AND input_ordinal < 128),
            kind TEXT NOT NULL CHECK(kind IN ('Artifact', 'AuxiliaryArtifact', 'CanonicalContext')),
            name TEXT NULL CHECK(name IS NULL OR length(name) BETWEEN 1 AND 64),
            artifact_id TEXT NULL CHECK(artifact_id IS NULL OR length(artifact_id) = 32),
            role TEXT NULL,
            variant TEXT NULL CHECK(variant IS NULL OR length(variant) BETWEEN 1 AND 128),
            recipe_identity_sha256 TEXT NULL CHECK(recipe_identity_sha256 IS NULL OR length(recipe_identity_sha256) = 64),
            schema_version TEXT NULL CHECK(schema_version IS NULL OR length(schema_version) BETWEEN 1 AND 128),
            identity_sha256 TEXT NULL CHECK(identity_sha256 IS NULL OR length(identity_sha256) = 64),
            selected_flag INTEGER NOT NULL CHECK(selected_flag IN (0, 1)),
            PRIMARY KEY(capture_id, node_id, input_ordinal),
            FOREIGN KEY(capture_id, node_id) REFERENCES processing_nodes(capture_id, node_id)
                ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
        ) STRICT;

        CREATE TABLE processing_outputs(
            output_identity_sha256 TEXT PRIMARY KEY CHECK(length(output_identity_sha256) = 64),
            capture_id TEXT NOT NULL,
            agent_id TEXT NOT NULL,
            node_id TEXT NOT NULL,
            artifact_id TEXT NOT NULL UNIQUE CHECK(length(artifact_id) = 32),
            role TEXT NOT NULL,
            variant TEXT NOT NULL,
            payload_relative_path TEXT NOT NULL,
            sidecar_relative_path TEXT NOT NULL,
            descriptor_json BLOB NOT NULL,
            recipe_identity_sha256 TEXT NOT NULL CHECK(length(recipe_identity_sha256) = 64),
            frame_artifact_recipe_version TEXT NULL,
            algorithms_json BLOB NOT NULL,
            compatibility_json BLOB NOT NULL,
            total_integration_ticks INTEGER NOT NULL,
            capture_sequence INTEGER NOT NULL CHECK(capture_sequence > 0),
            committed_unix_ms INTEGER NOT NULL,
            product_kind TEXT NULL CHECK(product_kind IS NULL OR product_kind IN ('PixelData', 'Metadata')),
            product_schema_version TEXT NULL CHECK(product_schema_version IS NULL OR length(product_schema_version) BETWEEN 1 AND 128),
            content_identity_sha256 TEXT NULL CHECK(content_identity_sha256 IS NULL OR length(content_identity_sha256) = 64),
            availability_state TEXT NOT NULL DEFAULT 'Available' CHECK(availability_state IN ('Available', 'Missing', 'Quarantined')),
            availability_reason TEXT NULL CHECK(availability_reason IS NULL OR length(availability_reason) BETWEEN 1 AND 128),
            unavailable_unix_ms INTEGER NULL,
            quarantine_relative_path TEXT NULL,
            CHECK((product_kind IS NULL AND product_schema_version IS NULL AND content_identity_sha256 IS NULL) OR
                  (product_kind IS NOT NULL AND product_schema_version IS NOT NULL AND content_identity_sha256 IS NOT NULL))
        ) STRICT;

        CREATE TABLE processing_output_sources(
            output_identity_sha256 TEXT NOT NULL CHECK(length(output_identity_sha256) = 64),
            source_ordinal INTEGER NOT NULL CHECK(source_ordinal >= 0 AND source_ordinal < 512),
            source_artifact_id TEXT NOT NULL CHECK(length(source_artifact_id) = 32),
            PRIMARY KEY(output_identity_sha256, source_ordinal),
            UNIQUE(output_identity_sha256, source_artifact_id),
            FOREIGN KEY(output_identity_sha256) REFERENCES processing_outputs(output_identity_sha256)
                ON DELETE CASCADE
        ) STRICT;

        CREATE TABLE processing_lifecycle_operations(
            operation_id TEXT PRIMARY KEY CHECK(length(operation_id) BETWEEN 1 AND 128),
            kind TEXT NOT NULL CHECK(kind IN ('quarantine', 'delete', 'orphan')),
            output_identity_sha256 TEXT NULL CHECK(output_identity_sha256 IS NULL OR length(output_identity_sha256) = 64),
            source_relative_path TEXT NULL,
            companion_relative_path TEXT NULL,
            destination_relative_path TEXT NOT NULL,
            reason TEXT NOT NULL CHECK(length(reason) BETWEEN 1 AND 128),
            observed_bytes INTEGER NOT NULL CHECK(observed_bytes >= 0),
            planned_unix_ms INTEGER NOT NULL
            ,phase TEXT NOT NULL DEFAULT 'planned' CHECK(phase IN ('planned', 'moved', 'database-completed', 'files-deleted')),
            CHECK((kind = 'quarantine' AND source_relative_path IS NOT NULL) OR kind IN ('orphan', 'delete'))
        ) STRICT;

        CREATE TABLE processing_reconciliation_state(
            state_key INTEGER PRIMARY KEY CHECK(state_key = 1),
            output_identity_sha256 TEXT NULL CHECK(output_identity_sha256 IS NULL OR length(output_identity_sha256) = 64),
            modern_sidecar_relative_path TEXT NULL,
            legacy_sidecar_relative_path TEXT NULL,
            payload_relative_path TEXT NULL
        ) STRICT;

        CREATE TABLE processing_output_diagnostics(
            diagnostic_id INTEGER PRIMARY KEY AUTOINCREMENT,
            output_identity_sha256 TEXT NOT NULL CHECK(length(output_identity_sha256) = 64),
            capture_id TEXT NOT NULL CHECK(length(capture_id) = 32),
            node_id TEXT NOT NULL,
            availability_state TEXT NOT NULL CHECK(availability_state IN ('Missing', 'Quarantined')),
            availability_reason TEXT NULL,
            descriptor_json BLOB NOT NULL,
            quarantine_relative_path TEXT NULL,
            recorded_unix_ms INTEGER NOT NULL
        ) STRICT;

        CREATE INDEX ix_processing_outputs_capture_node
            ON processing_outputs(capture_id, node_id);

        CREATE INDEX ix_processing_outputs_window
            ON processing_outputs(agent_id, node_id, role, capture_sequence);

        CREATE INDEX ix_processing_nodes_status
            ON processing_nodes(status, capture_id);

        CREATE INDEX ix_processing_nodes_recipe
            ON processing_nodes(upper(recipe_name), capture_id);

        CREATE INDEX ix_processing_outputs_role
            ON processing_outputs(role, capture_id);

        CREATE INDEX ix_processing_outputs_recipe
            ON processing_outputs(recipe_identity_sha256, capture_id);

        CREATE INDEX ix_processing_outputs_product
            ON processing_outputs(capture_id, product_schema_version, output_identity_sha256);

        CREATE INDEX ix_processing_outputs_astrometry_lookup
            ON processing_outputs(role, product_schema_version, capture_id, artifact_id, content_identity_sha256, availability_state)
            WHERE role = 'Metadata' AND product_schema_version = 'measured-astrometry-solution-v1';

        CREATE INDEX ix_processing_outputs_retention_available
            ON processing_outputs(committed_unix_ms, output_identity_sha256) WHERE availability_state = 'Available';

        CREATE INDEX ix_processing_outputs_retention_unavailable
            ON processing_outputs(unavailable_unix_ms, output_identity_sha256) WHERE availability_state <> 'Available';

        CREATE INDEX ix_processing_output_sources_artifact
            ON processing_output_sources(source_artifact_id, output_identity_sha256);

        CREATE INDEX ix_processing_node_inputs_artifact
            ON processing_node_inputs(artifact_id, capture_id, node_id);

        CREATE INDEX ix_processing_graph_revisions_name
            ON processing_graph_revisions(graph_name, created_unix_ms DESC);

        CREATE UNIQUE INDEX ix_processing_executions_live_capture
            ON processing_executions(capture_id) WHERE execution_class = 'Live';

        CREATE INDEX ix_processing_executions_status
            ON processing_executions(execution_class, status, accepted_unix_ms, execution_id);

        CREATE INDEX ix_processing_replay_work_claim
            ON processing_replay_work(state, priority DESC, available_unix_ms, work_id);

        CREATE INDEX ix_processing_node_attempts_history
            ON processing_node_attempts(execution_id, node_id, attempt_number DESC);

        CREATE INDEX ix_processing_execution_inputs_window
            ON processing_execution_inputs(capture_id, window_position, execution_id);

        CREATE INDEX ix_processing_execution_pins_active
            ON processing_execution_input_pins(raw_capture_row_id, execution_id) WHERE released_flag = 0;

        CREATE INDEX ix_processing_execution_output_pins_active
            ON processing_execution_output_input_pins(output_identity_sha256, execution_id) WHERE released_flag = 0;

        CREATE INDEX ix_processing_execution_outputs_publication
            ON processing_execution_outputs(output_identity_sha256, published_flag);

        CREATE INDEX ix_processing_graph_delivery_proposals_lookup
            ON processing_graph_delivery_proposals(disposition, local_revision_id, issued_unix_ms);

        CREATE INDEX ix_processing_graph_delivery_facts_pending
            ON processing_graph_delivery_facts(delivery_state, next_attempt_unix_ms, occurred_unix_ms);

        CREATE INDEX ix_processing_graph_delivery_facts_lifecycle
            ON processing_graph_delivery_facts(proposal_id, fact_kind)
            WHERE fact_kind IN ('Activated', 'RolledBack');

        CREATE UNIQUE INDEX ix_processing_graph_delivery_facts_settlement
            ON processing_graph_delivery_facts(proposal_id)
            WHERE fact_kind IN ('Accepted', 'Rejected', 'Expired');

        CREATE TABLE processing_centered_windows(
            window_sha256 TEXT PRIMARY KEY CHECK(length(window_sha256) = 64),
            deadline_utc_ticks INTEGER NOT NULL,
            registration_deadline_utc_ticks INTEGER NOT NULL CHECK(registration_deadline_utc_ticks > deadline_utc_ticks),
            checkpoint_json BLOB NOT NULL,
            reference_capture_id TEXT CHECK(reference_capture_id IS NULL OR length(reference_capture_id) = 32),
            closure_json BLOB,
            publication_json BLOB,
            failure_reason TEXT CHECK(failure_reason IS NULL OR length(failure_reason) BETWEEN 1 AND 128),
            terminal INTEGER NOT NULL DEFAULT 0 CHECK(terminal IN (0, 1)),
            CHECK(terminal = 0 OR closure_json IS NOT NULL OR failure_reason IN ('invalid-window-checkpoint','window-capacity-exhausted')),
            CHECK(failure_reason IS NULL OR (terminal = 1 AND publication_json IS NULL)),
            CHECK(publication_json IS NULL OR (closure_json IS NOT NULL AND terminal = 1))
        ) STRICT;

        CREATE INDEX ix_processing_centered_windows_pending
            ON processing_centered_windows(deadline_utc_ticks, window_sha256)
            WHERE terminal = 0;

        CREATE UNIQUE INDEX ix_processing_centered_windows_reference
            ON processing_centered_windows(reference_capture_id) WHERE reference_capture_id IS NOT NULL;

        CREATE TABLE processing_centered_attempt_calendar(
            attempt_id TEXT PRIMARY KEY,
            run_id TEXT NOT NULL,
            slot INTEGER NOT NULL CHECK(slot > 0),
            start_ticks INTEGER NOT NULL,
            interval_ticks INTEGER NOT NULL CHECK(interval_ticks > 0),
            integration_ticks INTEGER NOT NULL CHECK(integration_ticks >= 0),
            cadence TEXT NOT NULL,
            dispatched_ticks INTEGER NOT NULL,
            admitted_ticks INTEGER,
            expired_ticks INTEGER,
            expired_reason TEXT,
            window_sha256 TEXT REFERENCES processing_centered_windows(window_sha256),
            UNIQUE(run_id, slot)
        ) STRICT;

        CREATE TABLE processing_centered_product_clock(
            revision INTEGER PRIMARY KEY,
            settled_ticks INTEGER
        ) STRICT;

        CREATE INDEX ix_processing_centered_product_clock_pending
            ON processing_centered_product_clock(revision) WHERE settled_ticks IS NULL;

        CREATE TABLE processing_centered_window_holds(
            window_sha256 TEXT NOT NULL REFERENCES processing_centered_windows(window_sha256),
            owner_id TEXT NOT NULL,
            PRIMARY KEY(window_sha256, owner_id)
        ) STRICT;

        CREATE TABLE processing_centered_output_availability(
            change_id INTEGER PRIMARY KEY,
            output_identity_sha256 TEXT NOT NULL CHECK(length(output_identity_sha256) = 64),
            state TEXT NOT NULL CHECK(state IN ('Available', 'Missing', 'Quarantined', 'Expired')),
            reason TEXT,
            recorded_ticks INTEGER NOT NULL,
            observed_ticks INTEGER CHECK(observed_ticks >= recorded_ticks)
        ) STRICT;

        CREATE INDEX ix_processing_centered_output_availability_cutoff
            ON processing_centered_output_availability(output_identity_sha256, change_id DESC, recorded_ticks, state);

        CREATE INDEX ix_processing_centered_output_availability_pending
            ON processing_centered_output_availability(change_id) WHERE observed_ticks IS NULL;

        CREATE UNIQUE INDEX ix_processing_centered_view_live_bases
            ON processing_centered_view_bases(stream_id, reference_order, kind) WHERE recomputed_from IS NULL;

        CREATE INDEX ix_processing_centered_view_reference
            ON processing_centered_view_bases(stream_id, reference_id, kind, registered_utc);

        CREATE INDEX ix_processing_centered_view_capture
            ON processing_centered_view_bases(camera_id, reference_id);

        CREATE INDEX ix_processing_centered_view_single
            ON processing_centered_view_bases(stream_id, kind, reference_order DESC) WHERE recomputed_from IS NULL;

        CREATE INDEX ix_processing_centered_view_change_stream
            ON processing_centered_view_changes(stream_id, change_order);

        CREATE TABLE processing_centered_view_revisions (
            base_id TEXT NOT NULL REFERENCES processing_centered_view_bases(base_id),
            revision_id TEXT NOT NULL,
            change_order INTEGER NOT NULL UNIQUE REFERENCES processing_centered_view_changes(change_order),
            published_utc INTEGER NOT NULL,
            manifest TEXT NOT NULL,
            layers TEXT NOT NULL,
            PRIMARY KEY(base_id, revision_id)
        ) STRICT;

        CREATE INDEX ix_processing_centered_view_revision_order
            ON processing_centered_view_revisions(base_id, change_order);

        CREATE TABLE processing_centered_view_members (
            exposure_id TEXT NOT NULL,
            registered_order INTEGER NOT NULL REFERENCES processing_centered_view_changes(change_order),
            base_id TEXT NOT NULL REFERENCES processing_centered_view_bases(base_id),
            PRIMARY KEY(exposure_id, registered_order)
        ) STRICT;

        CREATE TABLE processing_centered_view_intervals (
            started_order INTEGER PRIMARY KEY REFERENCES processing_centered_view_changes(change_order),
            stream_id TEXT NOT NULL,
            camera_id TEXT NOT NULL,
            base_id TEXT NOT NULL,
            revision_id TEXT NOT NULL,
            started_utc INTEGER NOT NULL,
            ended_order INTEGER REFERENCES processing_centered_view_changes(change_order),
            ended_utc INTEGER,
            FOREIGN KEY(base_id, revision_id) REFERENCES processing_centered_view_revisions(base_id, revision_id),
            CHECK((ended_order IS NULL) = (ended_utc IS NULL)),
            CHECK(ended_order IS NULL OR ended_order > started_order)
        ) STRICT;

        CREATE UNIQUE INDEX ix_processing_centered_view_current
            ON processing_centered_view_intervals(camera_id) WHERE ended_order IS NULL;

        CREATE INDEX ix_processing_centered_view_current_stream
            ON processing_centered_view_intervals(stream_id) WHERE ended_order IS NULL;

        CREATE INDEX ix_processing_centered_view_history
            ON processing_centered_view_intervals(base_id, started_order);

        CREATE TABLE processing_centered_view_selections (
            owner TEXT NOT NULL,
            selection_id TEXT NOT NULL,
            base_id TEXT NOT NULL,
            revision_id TEXT NOT NULL,
            saved_utc INTEGER NOT NULL,
            enabled_layers TEXT NOT NULL,
            PRIMARY KEY(owner, selection_id),
            FOREIGN KEY(base_id, revision_id) REFERENCES processing_centered_view_revisions(base_id, revision_id)
        ) STRICT;

        CREATE INDEX ix_processing_centered_view_archive_reference
            ON processing_centered_view_bases(reference_id);

        CREATE TABLE processing_centered_view_cursors (
            agent_id TEXT NOT NULL,
            camera_id TEXT NOT NULL,
            consumed_revision INTEGER NOT NULL CHECK(consumed_revision > 0),
            PRIMARY KEY(agent_id, camera_id)
        ) STRICT;

        CREATE TABLE processing_centered_view_retry (
            agent_id TEXT NOT NULL,
            camera_id TEXT NOT NULL,
            revision INTEGER NOT NULL CHECK(revision > 0),
            retry_utc INTEGER NOT NULL,
            PRIMARY KEY(agent_id, camera_id, revision)
        ) STRICT;

        CREATE INDEX ix_processing_centered_view_retry_due
            ON processing_centered_view_retry(agent_id, camera_id, retry_utc, revision);

        CREATE TABLE processing_centered_view_window_work (
            window_sha256 TEXT PRIMARY KEY NOT NULL REFERENCES processing_centered_windows(window_sha256),
            live_base_id TEXT REFERENCES processing_centered_view_bases(base_id),
            retry_utc INTEGER,
            terminal_reason TEXT,
            retry_count INTEGER NOT NULL DEFAULT 0 CHECK(retry_count >= 0),
            CHECK(retry_utc IS NULL OR terminal_reason IS NULL)
        ) STRICT;

        CREATE INDEX ix_processing_centered_view_window_live_base
            ON processing_centered_view_window_work(live_base_id) WHERE live_base_id IS NOT NULL;

        CREATE INDEX ix_processing_centered_view_window_due
            ON processing_centered_view_window_work(retry_utc, window_sha256) WHERE retry_utc IS NOT NULL;

        CREATE TABLE processing_centered_view_trail_work (
            revision INTEGER PRIMARY KEY AUTOINCREMENT,
            capture_id TEXT NOT NULL,
            candidate_id TEXT NOT NULL,
            stage_key TEXT NOT NULL,
            stage_state TEXT NOT NULL,
            observed_utc INTEGER NOT NULL,
            projection_json TEXT,
            consumed INTEGER NOT NULL DEFAULT 0 CHECK(consumed IN (0, 1)),
            retry_utc INTEGER,
            UNIQUE(capture_id, candidate_id, stage_key)
        ) STRICT;

        CREATE INDEX ix_processing_centered_view_trail_due
            ON processing_centered_view_trail_work(revision) WHERE consumed = 0;

        CREATE INDEX ix_processing_centered_view_trail_capture
            ON processing_centered_view_trail_work(capture_id, revision);

        CREATE INDEX ix_processing_centered_windows_publication_retention
            ON processing_centered_windows(registration_deadline_utc_ticks)
            WHERE terminal = 1 AND publication_json IS NOT NULL;

        CREATE TABLE processing_centered_registration_input_failures(
            window_sha256 TEXT PRIMARY KEY REFERENCES processing_centered_windows(window_sha256),
            input_failure_json BLOB NOT NULL
        ) STRICT;

        CREATE INDEX ix_processing_centered_view_changes_base
            ON processing_centered_view_changes(base_id, selected_live, change_order);

        CREATE INDEX ix_processing_centered_view_members_base
            ON processing_centered_view_members(base_id);

        CREATE INDEX ix_processing_centered_view_members_order
            ON processing_centered_view_members(registered_order);

        CREATE INDEX ix_processing_centered_view_intervals_end
            ON processing_centered_view_intervals(ended_order);

        CREATE INDEX ix_processing_centered_view_bases_parent
            ON processing_centered_view_bases(recomputed_from);

        CREATE INDEX ix_processing_centered_view_selections_revision
            ON processing_centered_view_selections(base_id, revision_id);

        INSERT INTO capture_processing_schema(schema_key, version) VALUES (1, 1);
        """;
}
