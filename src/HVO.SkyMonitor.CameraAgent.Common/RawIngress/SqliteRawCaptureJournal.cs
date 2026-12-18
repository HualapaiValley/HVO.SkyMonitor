using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.Processing;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.CameraAgent.Common.RawIngress;

internal sealed partial class SqliteRawCaptureJournal(
    string databasePath,
    int busyTimeoutSeconds,
    Action<TimeSpan>? lockWaitRecorder = null,
    IRawIngressFaultInjector? faultInjector = null,
    Action<string, bool>? transactionRecorder = null,
    Action<bool>? checkpointRecorder = null,
    CaptureDistributionOptions? distributionOptions = null,
    ICaptureLaneFaultInjector? laneFaultInjector = null,
    Func<DateTimeOffset>? utcNow = null,
    TransientDetectionOptions? transientOptions = null,
    Action? inspectionSourceOpenedSeam = null,
    CenteredExposureProductChanges? centeredProductChanges = null,
    CenteredWindowWakeup? centeredWindowWakeup = null,
    FirstBootPauseIdentity? firstBootPause = null,
    bool usesSilo = false,
    long writerGeneration = 1,
    ILogger? logger = null)
{
    internal const int CurrentSchemaVersion = 1;
    internal const int ApplicationId = 0x48565249; // HVRI
    private static readonly Lazy<Dictionary<string, string>> CanonicalSchemaDefinitions =
        new(CreateCanonicalSchemaDefinitions);
    private static readonly JsonSerializerOptions ProcessingSerializerOptions = CreateProcessingSerializerOptions();
    private static readonly HashSet<string> SharedSchemaObjectNames = new(StringComparer.Ordinal)
    {
        "capture_processing_schema",
        "processing_nodes",
        "processing_node_inputs",
        "processing_outputs",
        "processing_output_sources",
        "processing_lifecycle_operations",
        "processing_reconciliation_state",
        "processing_output_diagnostics",
        "processing_graph_revisions",
        "processing_graph_registry_state",
        "processing_graph_commands",
        "processing_graph_delivery_proposals",
        "processing_graph_delivery_facts",
        "processing_executions",
        "processing_execution_nodes",
        "processing_node_attempts",
        "processing_execution_inputs",
        "processing_execution_input_pins",
        "processing_execution_output_input_pins",
        "processing_execution_outputs",
        "processing_execution_manifest_counts",
        "processing_replay_work",
        "ix_processing_outputs_capture_node",
        "ix_processing_outputs_window",
        "ix_processing_nodes_status",
        "ix_processing_nodes_recipe",
        "ix_processing_outputs_role",
        "ix_processing_outputs_recipe",
        "ix_processing_outputs_product",
        AstrometryJournalSchema.LookupIndexName,
        "ix_processing_outputs_retention_available",
        "ix_processing_outputs_retention_unavailable",
        "ix_processing_output_sources_artifact",
        "ix_processing_node_inputs_artifact",
        "ix_processing_graph_revisions_active",
        "ix_processing_graph_revisions_name",
        "ix_processing_graph_delivery_proposals_lookup",
        "ix_processing_graph_delivery_facts_pending",
        "ix_processing_graph_delivery_facts_lifecycle",
        "ix_processing_graph_delivery_facts_settlement",
        "ix_processing_executions_live_capture",
        "ix_processing_executions_status",
        "ix_processing_replay_work_claim",
        "ix_processing_node_attempts_history",
        "ix_processing_execution_inputs_window",
        "ix_processing_execution_pins_active",
        "ix_processing_execution_output_pins_active",
        "ix_processing_execution_outputs_publication",
        "processing_centered_view_bases", "ix_processing_centered_view_live_bases",
        "ix_processing_centered_view_reference", "ix_processing_centered_view_single",
        "ix_processing_centered_view_capture", "processing_centered_view_members",
        "processing_centered_view_changes", "ix_processing_centered_view_change_stream",
        "processing_centered_view_revisions", "ix_processing_centered_view_revision_order",
        "processing_centered_view_intervals", "ix_processing_centered_view_current",
        "ix_processing_centered_view_history", "processing_centered_view_selections", "ix_processing_centered_view_current_stream",
        "ix_processing_centered_view_archive_reference", "processing_centered_view_cursors",
        "processing_centered_view_retry", "ix_processing_centered_view_retry_due",
        "processing_centered_view_window_work", "ix_processing_centered_view_window_live_base",
        "ix_processing_centered_view_window_due",
        "processing_centered_view_trail_work", "ix_processing_centered_view_trail_due", "ix_processing_centered_view_trail_capture",
        "processing_centered_windows", "ix_processing_centered_windows_pending", "ix_processing_centered_windows_reference",
        "ix_processing_centered_windows_publication_retention", "processing_centered_registration_input_failures",
        "processing_centered_attempt_calendar", "processing_centered_product_clock", "processing_centered_window_holds",
        "ix_processing_centered_product_clock_pending",
        "processing_centered_output_availability", "ix_processing_centered_output_availability_cutoff",
        "ix_processing_centered_output_availability_pending",
        "transient_worker_frames",
        "ix_transient_worker_frames_ready",
        "transient_worker_candidates",
        "ix_transient_worker_candidates_pending"
    };
    private readonly string _databasePath = Path.GetFullPath(databasePath);
    private readonly int _busyTimeoutSeconds = busyTimeoutSeconds;
    private readonly Action<TimeSpan>? _lockWaitRecorder = lockWaitRecorder;
    private readonly IRawIngressFaultInjector _faultInjector = faultInjector ?? new NullRawIngressFaultInjector();
    private readonly Action<string, bool>? _transactionRecorder = transactionRecorder;
    private readonly Action<bool>? _checkpointRecorder = checkpointRecorder;
    private readonly CaptureDistributionOptions _distributionOptions = distributionOptions ?? new CaptureDistributionOptions();
    private readonly ICaptureLaneFaultInjector _laneFaultInjector = laneFaultInjector ?? new NullCaptureLaneFaultInjector();
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? SystemUtcNow;
    private readonly TransientDetectionOptions _transientOptions = transientOptions ?? new TransientDetectionOptions();
    private readonly Action? _inspectionSourceOpenedSeam = inspectionSourceOpenedSeam;
    private readonly CenteredWindowWakeup? _centeredWindowWakeup = centeredWindowWakeup;
    private readonly ILogger? _logger = logger;

    internal string DatabasePath => _databasePath;

    private static DateTimeOffset SystemUtcNow() => DateTimeOffset.UtcNow;

    private static JsonSerializerOptions CreateProcessingSerializerOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        return options;
    }

    internal Task InitializeAsync(CancellationToken cancellationToken)
        => InitializeAsync(DefaultLaneDefinitions, cancellationToken);

    internal async Task InitializeAsync(
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(laneDefinitions);
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        EnsureDatabaseFilesArePhysical();
        var initializeSchema = !File.Exists(_databasePath);
        if (!initializeSchema)
        {
            var inspection = await InspectExistingDatabaseAsync(cancellationToken).ConfigureAwait(false);
            initializeSchema = inspection is (0, 0, 0);
            if (!initializeSchema && (inspection.Version != CurrentSchemaVersion || inspection.ApplicationId != ApplicationId))
                throw UnsupportedSchema(inspection.Version, inspection.ApplicationId);
        }

        using var connection = await OpenUnconfiguredAsync(cancellationToken).ConfigureAwait(false);
        if (initializeSchema)
        {
            try
            {
                using var transaction = BeginImmediate(connection);
                using var identity = connection.CreateCommand();
                identity.Transaction = transaction;
                identity.CommandText = """
                    SELECT (SELECT user_version FROM pragma_user_version),
                           (SELECT application_id FROM pragma_application_id),
                           (SELECT COUNT(*) FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*');
                    """;
                using (var reader = await identity.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    if (reader.GetInt64(0) == CurrentSchemaVersion && reader.GetInt64(1) == ApplicationId)
                        throw new InvalidOperationException("Raw ingress SQLite schema was initialized concurrently; retry startup.");
                    if (reader.GetInt64(0) != 0 || reader.GetInt64(1) != 0 || reader.GetInt64(2) != 0)
                        throw UnsupportedSchema(reader.GetInt64(0), reader.GetInt64(1));
                }
                _faultInjector.Inject(RawIngressFaultPoint.AfterMigrationTransactionBegan);
                await ExecuteNonQueryAsync(connection, transaction, SchemaSql, cancellationToken).ConfigureAwait(false);
                await ExecuteNonQueryAsync(connection, transaction, StageEventSchemaSql, cancellationToken).ConfigureAwait(false);
                await ExecuteNonQueryAsync(connection, transaction, TransientSchemaSql, cancellationToken).ConfigureAwait(false);
                await ExecuteNonQueryAsync(
                    connection, transaction, TransientRuntimeOperationsSchemaSql, cancellationToken).ConfigureAwait(false);
                await ExecuteNonQueryAsync(
                    connection, transaction, CaptureScheduleSchemaSql, cancellationToken).ConfigureAwait(false);
                await ExecuteNonQueryAsync(
                    connection, transaction, CalibrationLibrarySchemaSql, cancellationToken).ConfigureAwait(false);
                await ExecuteNonQueryAsync(
                    connection, transaction, NamedProfileSchemaSql, cancellationToken).ConfigureAwait(false);
                await ExecuteNonQueryAsync(connection, transaction, CenteredSchemaSql, cancellationToken).ConfigureAwait(false);
                await ExecuteNonQueryAsync(connection, transaction, SiloAdmissionSql, cancellationToken).ConfigureAwait(false);
                if (firstBootPause is { } seed)
                {
                    // A Silo-layout clean install's first-boot pause (#1966) is written by the same transaction that
                    // creates the capture control tables, so the first durable control state is the installer-owned
                    // pause and a running version-0 row is never committed, even across an interruption here.
                    await HVO.SkyMonitor.CameraAgent.Common.Capture.SqliteCaptureControlStore.SeedFirstBootPauseAsync(
                        connection, transaction, seed, _utcNow(), cancellationToken).ConfigureAwait(false);
                }
                await ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    $"PRAGMA application_id = {ApplicationId}; PRAGMA user_version = {CurrentSchemaVersion};",
                    cancellationToken).ConfigureAwait(false);
                _faultInjector.Inject(RawIngressFaultPoint.BeforeMigrationCommit);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                _transactionRecorder?.Invoke("schema-initialization", true);
            }
            catch
            {
                _transactionRecorder?.Invoke("schema-initialization", false);
                throw;
            }
        }
        await ValidateIdentityAsync(connection, null, cancellationToken).ConfigureAwait(false);
        await ConfigureConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        await ValidateSchemaAsync(connection, cancellationToken, _busyTimeoutSeconds, verifyDatabase: !usesSilo).ConfigureAwait(false);
        await SynchronizeTransientPolicyAsync(connection, laneDefinitions, cancellationToken).ConfigureAwait(false);
        await SynchronizeLaneDefinitionsAsync(connection, laneDefinitions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates the raw ingress schema. <paramref name="verifyDatabase"/> also runs the whole-database
    /// <c>integrity_check</c> and <c>foreign_key_check</c>; a caller that runs them itself on the view it will
    /// use may pass <see langword="false"/> to keep only the structural checks.
    /// </summary>
    internal static async Task ValidateSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        int? expectedBusyTimeoutSeconds = null,
        bool verifyDatabase = true)
    {
        if (verifyDatabase)
        {
            var integrity = await ExecuteScalarStringAsync(connection, "PRAGMA integrity_check;", cancellationToken).ConfigureAwait(false);
            if (!string.Equals(integrity, "ok", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Raw ingress SQLite integrity check failed.");
            }
            if (await ExecuteScalarLongAsync(
                    connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;", cancellationToken).ConfigureAwait(false) != 0)
            {
                throw new InvalidDataException("Raw ingress SQLite foreign-key validation failed.");
            }
        }
        await ValidateCanonicalSchemaDefinitionsAsync(connection, null, cancellationToken).ConfigureAwait(false);
        var schemaObjectCount = await ExecuteScalarLongAsync(connection, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE name IN (
                'raw_capture_sequences', 'raw_capture_assignments', 'raw_captures', 'raw_capture_stage_events', 'raw_ingress_reconciliation',
                 'ix_raw_captures_discovery', 'ix_raw_captures_backlog', 'ix_raw_captures_retention',
                 'ix_raw_captures_gallery_time', 'ix_raw_captures_gallery_sequence',
                 'ix_raw_captures_gallery_state', 'ix_raw_captures_gallery_origin',
                'capture_lane_definitions', 'capture_lane_contexts', 'capture_lane_work',
                'ix_capture_lane_work_claim', 'ix_capture_lane_work_lease',
                'ix_capture_lane_work_backlog', 'ix_capture_lane_work_raw', 'ix_capture_lane_work_ordered',
                'transient_event_identities', 'transient_candidates', 'transient_candidate_sources',
                'ix_transient_candidates_backlog', 'ix_transient_candidates_operator',
                'transient_observation_bounds', 'ix_transient_observation_position', 'ix_transient_observation_long_end',
                'tr_observation_candidate_insert', 'tr_observation_candidate_update', 'tr_observation_source_insert',
                'tr_observation_source_update', 'tr_observation_source_delete',
                'ix_transient_candidate_sources_raw',
                 'transient_runtime_policy', 'transient_capture_work', 'transient_candidate_conflicts',
                 'transient_runtime_operations', 'ix_transient_runtime_operations_target',
                 'ix_transient_capture_work_backlog', 'ix_transient_candidate_conflicts_observed',
                 'ix_transient_candidate_conflicts_candidate',
                 'capture_control_state', 'capture_control_commands',
                 'capture_schedule_revisions', 'capture_schedule_state', 'capture_schedule_activations',
                 'capture_schedule_overrides', 'capture_schedule_commands',
                 'capture_schedule_expansions', 'capture_schedule_intervals', 'capture_schedule_unavailable',
                 'capture_schedule_admissions', 'capture_schedule_override_events',
                 'ix_capture_schedule_revisions_created', 'ix_capture_schedule_overrides_active',
                 'ix_capture_schedule_expansions_lookup', 'ix_capture_schedule_intervals_bounds',
                 'calibration_library_bundles', 'calibration_library_artifacts', 'calibration_library_state',
                 'calibration_library_activations', 'calibration_library_commands',
                 'calibration_acquisition_jobs', 'calibration_library_reconciliation',
                 'ix_calibration_library_bundles_selection', 'ix_calibration_library_bundles_created',
                 'ix_calibration_library_artifacts_role', 'ix_calibration_library_activations_history',
                  'ix_calibration_acquisition_jobs_camera', 'ux_calibration_acquisition_jobs_camera_nonterminal',
                   'ix_calibration_library_reconciliation_state',
                   'named_rig_profiles', 'named_equipment_definitions', 'named_equipment_revisions',
                   'named_rig_revisions', 'named_rig_selection', 'named_rig_selection_commands',
                   'named_rig_selection_receipts', 'tr_named_equipment_revisions_immutable',
                   'tr_named_equipment_revisions_no_delete', 'tr_named_rig_revisions_immutable',
                   'tr_named_rig_revisions_no_delete');
            """, cancellationToken).ConfigureAwait(false);
        if (schemaObjectCount != 83)
        {
            throw new InvalidDataException("Raw ingress SQLite schema is incomplete or drifted; fresh install required.");
        }
        await VerifyColumnsAsync(connection, "raw_captures", RawCaptureColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "raw_capture_stage_events", StageEventColumns, cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_raw_captures_gallery_time", "exposure_started_unix_ms,capture_sequence,raw_capture_row_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_raw_captures_gallery_sequence", "capture_sequence,raw_capture_row_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_raw_captures_gallery_state", "state,capture_sequence,raw_capture_row_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_raw_captures_gallery_origin", "evidence_origin,capture_sequence,raw_capture_row_id", cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_lane_definitions", LaneDefinitionColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_lane_contexts", LaneContextColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_lane_work", LaneWorkColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "transient_event_identities", TransientEventIdentityColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "transient_candidates", TransientCandidateColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "transient_candidate_sources", TransientCandidateSourceColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "transient_runtime_policy", TransientRuntimePolicyColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "transient_capture_work", TransientCaptureWorkColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "transient_candidate_conflicts", TransientCandidateConflictColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "transient_runtime_operations", TransientRuntimeOperationColumns, cancellationToken).ConfigureAwait(false);
        await VerifyTransientRuntimeOperationSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_control_state", CaptureControlStateColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_control_commands", CaptureControlCommandColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_revisions", CaptureScheduleRevisionColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_state", CaptureScheduleStateColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_activations", CaptureScheduleActivationColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_overrides", CaptureScheduleOverrideColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_commands", CaptureScheduleCommandColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_expansions", CaptureScheduleExpansionColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_intervals", CaptureScheduleIntervalColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_unavailable", CaptureScheduleUnavailableColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_admissions", CaptureScheduleAdmissionColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "capture_schedule_override_events", CaptureScheduleOverrideEventColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "calibration_library_bundles", CalibrationLibraryBundleColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "calibration_library_artifacts", CalibrationLibraryArtifactColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "calibration_library_state", CalibrationLibraryStateColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "calibration_library_activations", CalibrationLibraryActivationColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "calibration_library_commands", CalibrationLibraryCommandColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "calibration_acquisition_jobs", CalibrationAcquisitionJobColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "calibration_library_reconciliation", CalibrationLibraryReconciliationColumns, cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "named_rig_profiles", "profile_id,display_name,created_unix_ms,updated_unix_ms", cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "named_equipment_definitions", "definition_id,kind,display_name,created_unix_ms,updated_unix_ms", cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "named_equipment_revisions", "revision_id,definition_id,revision_number,definition_json,definition_sha256,created_unix_ms", cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "named_rig_revisions", "revision_id,profile_id,revision_number,camera_revision_id,optics_revision_id,mount_revision_id,rig_json,rig_sha256,source_schedule_revision_id,created_unix_ms", cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "named_rig_selection", "state_key,active_revision_id,pending_revision_id,pending_command_key,pending_schedule_revision_id,pending_schedule_version,version,updated_unix_ms", cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "named_rig_selection_commands", "idempotency_key,command_kind,expected_version,target_revision_id,actor,request_sha256,acknowledged_unvalidated,result_json,created_unix_ms,completed_unix_ms", cancellationToken).ConfigureAwait(false);
        await VerifyColumnsAsync(connection, "named_rig_selection_receipts", "receipt_id,idempotency_key,from_revision_id,to_revision_id,disposition,state_version,created_unix_ms,stage_command_key", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_capture_schedule_revisions_created", "created_unix_ms,revision_number", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_capture_schedule_overrides_active", "cleared_unix_ms,end_unix_ms,mode,override_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_capture_schedule_expansions_lookup", "revision_id,deployment_location_id,deployment_location_version,preview_start_unix_ms,preview_end_unix_ms", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_capture_schedule_intervals_bounds", "expansion_key,start_unix_ms,end_unix_ms,ordinal", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_calibration_library_bundles_selection", "publication_state,agent_id,rig_id,rig_profile_sha256,sensor_profile_sha256,effective_from_unix_ms,effective_until_unix_ms,bundle_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_calibration_library_bundles_created", "created_unix_ms,bundle_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_calibration_library_artifacts_role", "bundle_id,role,reference_kind,source_index,ordinal", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_calibration_library_activations_history", "activated_unix_ms,activation_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_calibration_acquisition_jobs_camera", "camera_key,state,created_unix_ms,job_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ux_calibration_acquisition_jobs_camera_nonterminal", "camera_key", cancellationToken).ConfigureAwait(false);
        await VerifyPartialUniqueIndexAsync(
            connection,
            "calibration_acquisition_jobs",
            "ux_calibration_acquisition_jobs_camera_nonterminal",
            "WHERE state NOT IN ('published', 'failed', 'cancelled')",
            cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_calibration_library_reconciliation_state", "operation_state,observed_unix_ms,reconciliation_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_capture_lane_work_claim", "lane_name,state,available_unix_ms,work_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_capture_lane_work_lease", "state,lease_expires_unix_ms", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_capture_lane_work_backlog", "lane_name,state,created_unix_ms", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_capture_lane_work_raw", "raw_capture_row_id,required,state", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_capture_lane_work_ordered", "lane_name,agent_id,capture_sequence", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_transient_candidates_backlog", "state,created_unix_ms,candidate_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_transient_candidates_operator", "created_unix_ms,candidate_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_transient_candidate_sources_raw", "raw_capture_row_id,candidate_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_transient_capture_work_backlog", "state,created_unix_ms,raw_capture_row_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_transient_candidate_conflicts_observed", "observed_unix_ms,conflict_id", cancellationToken).ConfigureAwait(false);
        await VerifyIndexAsync(connection, "ix_transient_candidate_conflicts_candidate", "candidate_id,conflict_id", cancellationToken).ConfigureAwait(false);
        if (expectedBusyTimeoutSeconds is { } busyTimeoutSeconds)
        {
            await VerifyConnectionSettingsAsync(connection, busyTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        }
    }

    internal Task<RawCaptureIdentity> ReserveIdentityAsync(
        string agentId,
        Guid captureId,
        Guid artifactId,
        CancellationToken cancellationToken)
        => TrackTransactionAsync(
            "identity",
            () => ReserveIdentityCoreAsync(agentId, captureId, artifactId, cancellationToken));

    internal async Task<(bool Exists, bool EvidenceRetained)> ReadCommittedCaptureStateAsync(
        Guid captureId,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT raw_artifact_id, payload_relative_path, sidecar_relative_path, state FROM raw_captures WHERE capture_id = $capture_id;";
        command.Parameters.AddWithValue("$capture_id", captureId.ToString("N"));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (false, false);
        }
        var committed = reader.GetString(3) == "committed";
        if (usesSilo || !committed)
            return (true, committed);

        var root = Path.GetDirectoryName(Path.GetDirectoryName(_databasePath)!)!;
        var stage = RawIngressFileStore.GetPaths(root, Guid.ParseExact(reader.GetString(0), "N"));
        if (stage.PayloadRelativePath != reader.GetString(1) || stage.SidecarRelativePath != reader.GetString(2))
            return (true, false);

        RawIngressFileStore.EnsureNoSymbolicLinks(root, stage.PayloadAbsolutePath);
        RawIngressFileStore.EnsureNoSymbolicLinks(root, stage.SidecarAbsolutePath);
        return (true, File.Exists(stage.PayloadAbsolutePath) && File.Exists(stage.SidecarAbsolutePath));
    }

    internal async Task<bool> IsCaptureArtifactCommittedAsync(
        Guid captureId,
        Guid artifactId,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM raw_captures WHERE capture_id = $capture_id AND raw_artifact_id = $artifact_id AND state = 'committed';";
        command.Parameters.AddWithValue("$capture_id", captureId.ToString("N"));
        command.Parameters.AddWithValue("$artifact_id", artifactId.ToString("N"));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async Task<RawCaptureIdentity> ReserveIdentityCoreAsync(
        string agentId,
        Guid captureId,
        Guid artifactId,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = BeginImmediate(connection);
        using (var existing = connection.CreateCommand())
        {
            existing.Transaction = transaction;
            existing.CommandText = "SELECT agent_id, capture_sequence, raw_artifact_id FROM raw_capture_assignments WHERE capture_id = $capture_id;";
            existing.Parameters.AddWithValue("$capture_id", captureId.ToString("N"));
            using var reader = await existing.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var existingAgent = reader.GetString(0);
                var sequence = reader.GetInt64(1);
                var existingArtifact = Guid.ParseExact(reader.GetString(2), "N");
                if (!string.Equals(existingAgent, agentId, StringComparison.Ordinal) || existingArtifact != artifactId)
                {
                    throw new RawIngressConflictException("Capture identity is already assigned to different immutable facts.");
                }
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new RawCaptureIdentity(agentId, sequence, captureId, artifactId);
            }
        }

        long allocatedSequence;
        using (var allocate = connection.CreateCommand())
        {
            var firstSequence = usesSilo && writerGeneration > 1 ? SiloGenerationWitnessRecord.FirstIdentity(writerGeneration) : 1;
            var lastSequence = usesSilo ? SiloGenerationWitnessRecord.FirstIdentity(writerGeneration + 1) - 1 : long.MaxValue;
            allocate.Transaction = transaction;
            allocate.CommandText = """
                INSERT INTO raw_capture_sequences(agent_id, last_sequence)
                VALUES ($agent_id, $first)
                ON CONFLICT(agent_id) DO UPDATE SET last_sequence = MAX(last_sequence + 1, $first)
                WHERE last_sequence < $last
                RETURNING last_sequence;
                """;
            allocate.Parameters.AddWithValue("$agent_id", agentId);
            allocate.Parameters.AddWithValue("$first", firstSequence);
            allocate.Parameters.AddWithValue("$last", lastSequence);
            var result = await allocate.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            allocatedSequence = result is long sequence ? sequence :
                throw new RawIngressConflictException("The installed writer exhausted its capture identity range.");
        }
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO raw_capture_assignments(capture_id, raw_artifact_id, agent_id, capture_sequence)
                VALUES ($capture_id, $artifact_id, $agent_id, $capture_sequence);
                """;
            insert.Parameters.AddWithValue("$capture_id", captureId.ToString("N"));
            insert.Parameters.AddWithValue("$artifact_id", artifactId.ToString("N"));
            insert.Parameters.AddWithValue("$agent_id", agentId);
            insert.Parameters.AddWithValue("$capture_sequence", allocatedSequence);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new RawCaptureIdentity(agentId, allocatedSequence, captureId, artifactId);
    }

    internal Task<RawIngressOutcome> CommitAsync(RawIngressJournalEntry entry, CancellationToken cancellationToken)
        => CommitAsync(entry, null, null, DefaultLaneDefinitions, cancellationToken);

    internal Task<RawIngressOutcome> CommitAsync(
        RawIngressJournalEntry entry,
        byte[]? contextJson,
        string? contextSha256,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        ProcessingLiveExecutionSeed? liveExecution,
        CancellationToken cancellationToken) =>
        CommitAsync(entry, contextJson, contextSha256, laneDefinitions, liveExecution, null, null, cancellationToken);

    internal Task<RawIngressOutcome> CommitAsync(
        RawIngressJournalEntry entry,
        byte[]? contextJson,
        string? contextSha256,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        ProcessingLiveExecutionSeed? liveExecution,
        CaptureSetpoint? centeredRequest,
        string? predecessorContextSha256,
        CancellationToken cancellationToken)
        => TrackTransactionAsync(
            "commit",
            () => CommitCoreAsync(entry, contextJson, contextSha256, laneDefinitions, liveExecution,
                centeredRequest, predecessorContextSha256, cancellationToken));

    internal Task<RawIngressOutcome> CommitAsync(
        RawIngressJournalEntry entry,
        byte[]? contextJson,
        string? contextSha256,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        CancellationToken cancellationToken)
        => CommitAsync(entry, contextJson, contextSha256, laneDefinitions, null, cancellationToken);

    private async Task<RawIngressOutcome> CommitCoreAsync(
        RawIngressJournalEntry entry,
        byte[]? contextJson,
        string? contextSha256,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        ProcessingLiveExecutionSeed? liveExecution,
        CaptureSetpoint? centeredRequest,
        string? predecessorContextSha256,
        CancellationToken cancellationToken)
    {
        using var integrity = DeploymentLocation.RetainedIntegrityLedger.BeginJournal(_databasePath, entry.CaptureId.ToString("N"), entry.ManifestJson);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = BeginImmediate(connection);
        _faultInjector.Inject(RawIngressFaultPoint.AfterJournalTransactionBegan);
        var claims = await ReadClaimsAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
        await VerifyCenteredRequestAsync(connection, transaction, entry, centeredRequest,
            allowUnbound: claims.Count == 0, cancellationToken).ConfigureAwait(false);
        if (claims.Count > 0)
        {
            if (claims.Count == 1 && IsExact(claims[0], entry))
            {
                var existingRowId = await ReadRawRowIdAsync(connection, transaction, entry.CaptureId, cancellationToken).ConfigureAwait(false);
                await InsertContextAsync(
                    connection, transaction, existingRowId, contextJson, contextSha256, predecessorContextSha256, cancellationToken)
                    .ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return RawIngressOutcome.Existing;
            }
            throw new RawIngressConflictException("Raw capture identity or path conflicts with committed immutable evidence.");
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = InsertCaptureSql;
        AddEntryParameters(command, entry);
        command.Parameters.AddWithValue("$committed", _utcNow().ToUniversalTime().ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var rawRowId = await ReadLastInsertRowIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (usesSilo)
            await TrackSiloAdmissionAsync(connection, transaction, rawRowId, entry, cancellationToken).ConfigureAwait(false);
        await InsertContextAsync(
            connection, transaction, rawRowId, contextJson, contextSha256, cancellationToken).ConfigureAwait(false);
        var idleHistoryRetired = await InsertLaneWorkAsync(
            connection, transaction, rawRowId, entry, laneDefinitions, cancellationToken).ConfigureAwait(false);
        if (liveExecution is not null)
        {
            await InsertLiveExecutionAsync(
                connection, transaction, rawRowId, entry, liveExecution, cancellationToken).ConfigureAwait(false);
        }
        await BindCenteredAdmissionAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
        var centeredProductPublished = entry.CenteredExposure is not null && liveExecution is not null &&
            await SqliteCaptureProcessingStore.PublishMissingCenteredLinearAsync(
                connection, transaction, liveExecution.ExecutionId, cancellationToken).ConfigureAwait(false);
        _laneFaultInjector.Inject(CaptureLaneFaultPoint.AfterWorkRowsInserted);
        _faultInjector.Inject(RawIngressFaultPoint.AfterJournalRowInserted);
        _faultInjector.Inject(RawIngressFaultPoint.BeforeJournalTransactionCommit);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogIdleHistoryRetirementIfNeeded(idleHistoryRetired, entry.PayloadLength);
        if (centeredProductPublished) centeredProductChanges?.NotifyCommitted();
        await NotifyCenteredAdmissionCommittedAsync(connection, entry).ConfigureAwait(false);
        return RawIngressOutcome.Committed;
    }

    /// <summary>
    /// Whether this journal records a capture admission state other than running: a durable pause, or one being
    /// acquired. A journal with no recorded state has never been paused, and every installer swap records its pause
    /// before it stops the previous image.
    /// </summary>
    internal async Task<bool> HasDurablePauseAsync(CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state FROM capture_control_state WHERE state_key = 1;";
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string state &&
               !string.Equals(state, "running", StringComparison.Ordinal);
    }

    /// <summary>
    /// The captures, as <c>N</c>-format IDs, whose canonical scene node is durably complete. A snapshot restore
    /// rewinds processing nodes with this journal. A journal the processing store has not initialized has none.
    /// </summary>
    internal async Task<IReadOnlySet<string>> ReadCompletedCanonicalSceneCapturesAsync(CancellationToken cancellationToken)
    {
        var captures = new HashSet<string>(StringComparer.Ordinal);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = 'processing_nodes';";
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 0)
                return captures;
        }
        using var command = connection.CreateCommand();
        // Matches the recipe as ix_processing_nodes_recipe indexes it.
        command.CommandText = """
            SELECT node.capture_id FROM processing_nodes node
            WHERE upper(node.recipe_name) = $recipe AND node.status = $status
              AND NOT (node.node_id = $prediction_node COLLATE NOCASE AND node.output_variant IS $prediction_variant
                       AND EXISTS (SELECT 1 FROM centered_exposure_attempts attempt WHERE attempt.capture_id = node.capture_id));
            """;
        command.Parameters.AddWithValue("$recipe", BuiltInProcessingRecipes.ProjectedScene.ToUpperInvariant());
        command.Parameters.AddWithValue("$prediction_node", ExposureCatalogPredictionProducts.StepAlias);
        command.Parameters.AddWithValue("$prediction_variant", ExposureCatalogPredictionProducts.Variant);
        command.Parameters.AddWithValue("$status", nameof(DurableProcessingNodeStatus.Completed));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            captures.Add(reader.GetString(0));
        return captures;
    }

    /// <summary>
    /// The committed captures whose lane work ended because processing found their evidence unusable. Every
    /// consumer verifies a payload's checksum before it uses it, so this is where a payload whose content no longer
    /// matches is recorded; an operator release moves the lane work on, and a quarantine changes the capture's state.
    /// </summary>
    internal async Task<IReadOnlySet<Guid>> ReadReportedEvidenceFailuresAsync(CancellationToken cancellationToken)
    {
        var captures = new HashSet<Guid>();
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT raw.capture_id
            FROM capture_lane_work work
            JOIN raw_captures raw ON raw.raw_capture_row_id = work.raw_capture_row_id
            WHERE work.state = 'quarantined' AND work.failure_reason IN ('evidence-unavailable', 'evidence-invalid')
              AND raw.state = 'committed';
            """;
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            captures.Add(Guid.ParseExact(reader.GetString(0), "N"));
        return captures;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "The storage layout only selects between two constant queries.")]
    internal async Task<(long Count, long Bytes, DateTimeOffset? Oldest, long LargestAdmissionBytes)> ReadHeldTotalsAsync(
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = usesSilo ? """
            SELECT COUNT(*), COALESCE(SUM(pending.staged_bytes), 0), MIN(raw.durable_ingress_unix_ms), COALESCE(MAX(pending.staged_bytes), 0)
            FROM silo_raw_admissions pending JOIN raw_captures raw ON raw.raw_capture_row_id = pending.raw_capture_row_id;
            """ : """
            SELECT COUNT(*), COALESCE(SUM(payload_length), 0), MIN(durable_ingress_unix_ms)
            FROM raw_captures WHERE retention_hold = 1 OR EXISTS (
                SELECT 1 FROM raw_capture_stage_events disposition
                WHERE disposition.raw_capture_row_id = raw_captures.raw_capture_row_id
                  AND disposition.stage_key GLOB 'raw-evidence-release.*');
            """;
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        DateTimeOffset? oldest = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
            ? null
            : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2));
        return (
            reader.GetInt64(0),
            reader.GetInt64(1),
            oldest,
            usesSilo ? reader.GetInt64(3) : 0);
    }

    /// <summary>
    /// Visits one manifest at a time using the primary-key cursor. Each reader closes before the caller
    /// validates payloads or repairs state, so slow file I/O cannot pin the WAL for the entire history.
    /// The initial high-water mark bounds the scan while each reader remains short-lived.
    /// </summary>
    internal IAsyncEnumerable<RawIngressJournalEntry> EnumerateAsync(CancellationToken cancellationToken)
        => EnumerateCoreAsync(unboundLiveOnly: false, cancellationToken);

    internal IAsyncEnumerable<RawIngressJournalEntry> EnumerateUnboundLiveCapturesAsync(CancellationToken cancellationToken)
        => EnumerateCoreAsync(unboundLiveOnly: true, cancellationToken);

    private async IAsyncEnumerable<RawIngressJournalEntry> EnumerateCoreAsync(
        bool unboundLiveOnly,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var maximumRowId = await ExecuteScalarLongAsync(
            connection, "SELECT COALESCE(MAX(raw_capture_row_id), 0) FROM raw_captures;", cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        if (unboundLiveOnly)
        {
            command.CommandText = """
                SELECT raw.agent_id, raw.capture_sequence, raw.capture_id, raw.raw_artifact_id,
                       raw.descriptor_sha256, raw.manifest_sha256, raw.payload_sha256, raw.payload_length,
                       raw.payload_relative_path, raw.sidecar_relative_path, raw.manifest_json,
                       raw.exposure_started_unix_ms, raw.durable_ingress_unix_ms, raw.state,
                       raw.retention_hold, raw.evidence_origin, raw.raw_capture_row_id, 0
                FROM raw_captures raw
                JOIN capture_lane_work work ON work.raw_capture_row_id = raw.raw_capture_row_id
                                             AND work.lane_name = 'standard'
                LEFT JOIN processing_executions execution ON execution.capture_id = raw.capture_id
                                                           AND execution.execution_class = 'Live'
                WHERE raw.raw_capture_row_id >= $cursor AND raw.raw_capture_row_id <= $maximum
                  AND raw.state = 'committed' AND work.state IN ('pending', 'leased', 'retry_wait')
                  AND execution.execution_id IS NULL
                ORDER BY raw.raw_capture_row_id LIMIT 1;
                """;
        }
        else
        {
            command.CommandText = """
                SELECT agent_id, capture_sequence, capture_id, raw_artifact_id,
                       descriptor_sha256, manifest_sha256, payload_sha256, payload_length,
                       payload_relative_path, sidecar_relative_path, manifest_json,
                       exposure_started_unix_ms, durable_ingress_unix_ms, state, retention_hold, evidence_origin,
                       raw_capture_row_id,
                       EXISTS (SELECT 1 FROM raw_capture_stage_events terminal
                           WHERE terminal.raw_capture_row_id = raw_captures.raw_capture_row_id
                             AND terminal.stage_key = 'raw-evidence-written-off')
                FROM raw_captures
                WHERE raw_capture_row_id >= $cursor AND raw_capture_row_id <= $maximum
                ORDER BY raw_capture_row_id LIMIT 1;
                """;
        }
        // INTEGER PRIMARY KEY permits every Int64 value, including zero and negative retained keys.
        var cursor = command.Parameters.AddWithValue("$cursor", long.MinValue);
        command.Parameters.AddWithValue("$maximum", maximumRowId);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RawIngressJournalEntry entry;
            long rowId;
            using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) yield break;
                entry = ReadEntry(reader) with { EvidenceWrittenOff = reader.GetInt64(17) != 0 };
                rowId = reader.GetInt64(16);
            }
            yield return entry;
            if (rowId == long.MaxValue) yield break;
            cursor.Value = rowId + 1;
        }
    }

    internal async Task<IReadOnlyList<RawIngressJournalEntry>> ReadAllAsync(CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT agent_id, capture_sequence, capture_id, raw_artifact_id,
                   descriptor_sha256, manifest_sha256, payload_sha256, payload_length,
                   payload_relative_path, sidecar_relative_path, manifest_json,
                   exposure_started_unix_ms, durable_ingress_unix_ms, state, retention_hold, evidence_origin
            FROM raw_captures
            ORDER BY agent_id, capture_sequence;
            """;
        var entries = new List<RawIngressJournalEntry>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }
        return entries;
    }

    internal async Task<CaptureLaneEnvelope?> ReadRecoveredLaneEnvelopeAsync(
        RawIngressJournalEntry entry,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT context.context_json, context.context_sha256
            FROM raw_captures raw
            JOIN capture_lane_contexts context ON context.raw_capture_row_id = raw.raw_capture_row_id
            WHERE raw.capture_id = $capture AND raw.raw_artifact_id = $artifact;
            """;
        command.Parameters.AddWithValue("$capture", entry.CaptureId.ToString("N"));
        command.Parameters.AddWithValue("$artifact", entry.ArtifactId.ToString("N"));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return CaptureLaneEnvelopeSerializer.Deserialize(
            await reader.GetFieldValueAsync<byte[]>(0, cancellationToken).ConfigureAwait(false),
            reader.GetString(1));
    }

    internal async Task BindRecoveredLiveExecutionAsync(
        RawIngressJournalEntry entry,
        byte[] contextJson,
        string contextSha256,
        ProcessingLiveExecutionSeed execution,
        bool manifestFallback,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = BeginImmediate(connection);
        long rawRowId;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = """
                SELECT raw_capture_row_id FROM raw_captures raw
                WHERE capture_id = $capture AND raw_artifact_id = $artifact AND state = 'committed'
                  AND EXISTS (SELECT 1 FROM capture_lane_work work
                              WHERE work.raw_capture_row_id = raw.raw_capture_row_id
                                AND work.lane_name = 'standard'
                                AND work.state IN ('pending', 'leased', 'retry_wait'))
                  AND NOT EXISTS (SELECT 1 FROM processing_executions existing
                                  WHERE existing.capture_id = raw.capture_id
                                    AND existing.execution_class = 'Live');
                """;
            read.Parameters.AddWithValue("$capture", entry.CaptureId.ToString("N"));
            read.Parameters.AddWithValue("$artifact", entry.ArtifactId.ToString("N"));
            var result = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (result is null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            rawRowId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
        }
        await UpsertRecoveredContextAsync(
            connection, transaction, rawRowId, contextJson, contextSha256, manifestFallback, cancellationToken).ConfigureAwait(false);
        await InsertLiveExecutionAsync(
            connection, transaction, rawRowId, entry, execution, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal const string RawRetentionHoldPredicate = """
        raw.retention_hold = 1 OR EXISTS (
            SELECT 1 FROM centered_exposure_attempts attempt
            WHERE attempt.source_capture_id = raw.capture_id AND attempt.status = 'pending'
        ) OR EXISTS (
            SELECT 1 FROM centered_exposure_holds hold
            WHERE hold.capture_id = raw.capture_id AND hold.expires_unix_ms > $centered_now
        ) OR EXISTS (
            SELECT 1 FROM raw_capture_stage_events disposition
            WHERE disposition.raw_capture_row_id = raw.raw_capture_row_id
              AND disposition.stage_key GLOB 'raw-evidence-release.*'
        )
        """;

    internal async Task<IReadOnlyList<Guid>> ReadRetentionHoldsAsync(CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = $$"""
            SELECT raw_artifact_id
            FROM raw_captures raw
            WHERE {{RawRetentionHoldPredicate}}
            ORDER BY agent_id, capture_sequence;
            """;
        command.Parameters.AddWithValue("$centered_now", _utcNow().ToUnixTimeMilliseconds());
        var holds = new List<Guid>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            holds.Add(Guid.ParseExact(reader.GetString(0), "N"));
        }
        return holds;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "The optional clause is selected from a fixed internal schema capability and values remain parameterized.")]
    private async Task SynchronizeLaneDefinitionsAsync(
        SqliteConnection connection,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        CancellationToken cancellationToken)
    {
        try
        {
            using var transaction = BeginImmediate(connection);
            using (var disableDefinitions = connection.CreateCommand())
            {
                disableDefinitions.Transaction = transaction;
                disableDefinitions.CommandText =
                    "UPDATE capture_lane_definitions SET enabled = 0, updated_unix_ms = $now;";
                disableDefinitions.Parameters.AddWithValue("$now", _utcNow().ToUnixTimeMilliseconds());
                await disableDefinitions.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await UpsertLaneDefinitionsAsync(connection, transaction, laneDefinitions, cancellationToken).ConfigureAwait(false);
            using (var orphaned = connection.CreateCommand())
            {
                orphaned.Transaction = transaction;
                orphaned.CommandText = """
                    SELECT w.lane_name
                    FROM capture_lane_work w
                    JOIN capture_lane_definitions d ON d.lane_name = w.lane_name
                    WHERE w.required = 1 AND w.state NOT IN ('completed', 'abandoned') AND d.enabled = 0
                    LIMIT 1;
                    """;
                var orphanedLane = Convert.ToString(
                    await orphaned.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(orphanedLane))
                {
                    throw new InvalidOperationException(
                        $"Required capture lane '{orphanedLane}' has unfinished durable work and cannot be removed.");
                }
            }
            using (var abandonDisabled = connection.CreateCommand())
            {
                abandonDisabled.Transaction = transaction;
                abandonDisabled.CommandText = """
                UPDATE capture_lane_work
                SET state = 'abandoned', failure_reason = 'disabled', updated_unix_ms = $now,
                    lease_token = NULL, lease_owner = NULL, lease_expires_unix_ms = NULL
                WHERE required = 0 AND state IN ('pending', 'leased', 'retry_wait', 'quarantined')
                  AND lane_name IN (SELECT lane_name FROM capture_lane_definitions WHERE enabled = 0);
                """;
                abandonDisabled.Parameters.AddWithValue("$now", _utcNow().ToUnixTimeMilliseconds());
                await abandonDisabled.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            var executionPinClause = await HasExecutionPinsAsync(connection, transaction, cancellationToken).ConfigureAwait(false)
                ? "OR EXISTS (SELECT 1 FROM processing_execution_input_pins WHERE raw_capture_row_id = raw_captures.raw_capture_row_id AND released_flag = 0)"
                : string.Empty;
            await ExecuteNonQueryAsync(
                connection,
                transaction,
                $"""
                UPDATE raw_captures
                SET retention_hold = CASE WHEN
                    EXISTS (
                        SELECT 1 FROM capture_lane_work
                        WHERE capture_lane_work.raw_capture_row_id = raw_captures.raw_capture_row_id
                          AND ((required = 1 AND state NOT IN ('completed', 'abandoned')) OR state = 'leased'))
                    OR EXISTS (
                        SELECT 1
                        FROM transient_candidate_sources s
                        JOIN transient_candidates c ON c.candidate_id = s.candidate_id
                        WHERE s.raw_capture_row_id = raw_captures.raw_capture_row_id
                          AND c.source_hold_released = 0)
                    OR EXISTS (
                        SELECT 1 FROM transient_capture_work
                        WHERE raw_capture_row_id = raw_captures.raw_capture_row_id
                          AND state = 'pending')
                    {executionPinClause}
                    THEN 1 ELSE 0 END;
                """,
                cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _transactionRecorder?.Invoke("lane-policy", true);
        }
        catch
        {
            _transactionRecorder?.Invoke("lane-policy", false);
            throw;
        }
    }

    private static async ValueTask<bool> HasExecutionPinsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = 'processing_execution_input_pins';";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    internal async Task<bool> HasActiveMeteorDrainWorkAsync(CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await HasActiveTransientWorkAsync(connection, null, allowIdleHistory: true, cancellationToken)
            .ConfigureAwait(false);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "The schema probe selects between two fixed transient-work predicates.")]
    private static async Task<bool> HasActiveTransientWorkAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        bool allowIdleHistory,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var historyExclusion = allowIdleHistory &&
            await TransientLanePressure.ForSchemaAsync(command, cancellationToken).ConfigureAwait(false) == TransientLanePressure.WithHistory
                ? "AND NOT EXISTS (SELECT 1 FROM transient_worker_frames f WHERE f.raw_capture_row_id = work.raw_capture_row_id AND f.state = 'history')"
                : string.Empty;
        // The other predicates protect history with unresolved dispatch, candidate or abandonment state.
        command.CommandText = SqliteCaptureLaneStore.ValidTransientAbandonmentsCteSql + "\n" + $"""
            SELECT EXISTS (SELECT 1 FROM capture_lane_work
                           WHERE lane_name = 'transient' AND state NOT IN ('completed', 'abandoned'))
                OR EXISTS (SELECT 1 FROM transient_capture_work work
                           WHERE state = 'quarantined'
                              OR (state IN ('pending', 'candidate_persisted') {historyExclusion})
                              OR (state = 'abandoned' AND NOT EXISTS (SELECT 1 FROM valid_abandonments operation
                                  WHERE operation.raw_capture_row_id = work.raw_capture_row_id
                                    AND operation.lane_work_id = work.lane_work_id
                                    AND operation.completed_unix_ms = work.updated_unix_ms)))
                OR EXISTS (SELECT 1 FROM transient_candidates WHERE source_hold_released = 0 OR phase = 'quarantined')
                OR EXISTS (SELECT 1 FROM transient_candidate_conflicts);
            """;
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! != 0;
    }

    private async Task SynchronizeTransientPolicyAsync(
        SqliteConnection connection,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        CancellationToken cancellationToken)
    {
        using var transaction = BeginImmediate(connection);
        string? persistedMode = null;
        bool persistedRequired = false;
        int persistedTimeoutMinutes = 0;
        using (var policy = connection.CreateCommand())
        {
            policy.Transaction = transaction;
            policy.CommandText = "SELECT mode, required, candidate_timeout_minutes FROM transient_runtime_policy WHERE policy_key = 1;";
            using var reader = await policy.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                persistedMode = reader.GetString(0);
                persistedRequired = reader.GetBoolean(1);
                persistedTimeoutMinutes = reader.GetInt32(2);
            }
        }
        var desiredLane = laneDefinitions.SingleOrDefault(static lane => lane.Name == "transient");
        var desiredMode = _transientOptions.Mode switch
        {
            TransientOperatingMode.Off => "off",
            TransientOperatingMode.Edge => "edge",
            _ => throw new InvalidOperationException("Transient operating mode is invalid.")
        };
        var legacyLaneExists = false;
        using (var legacy = connection.CreateCommand())
        {
            legacy.Transaction = transaction;
            legacy.CommandText = "SELECT EXISTS(SELECT 1 FROM capture_lane_definitions WHERE lane_name = 'transient');";
            legacyLaneExists = Convert.ToInt64(
                await legacy.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture) == 1;
        }
        // Match the operator drain check for an established Edge lane. Its idle causal history can stay
        // available across an Edge policy change. An Off transition retires that history below.
        var allowIdleHistory = persistedMode == "edge";
        var active = await HasActiveTransientWorkAsync(connection, transaction, allowIdleHistory, cancellationToken)
            .ConfigureAwait(false);
        if (persistedMode is null && legacyLaneExists && active)
        {
            throw new InvalidOperationException(
                "Legacy custom 'transient' lane has unfinished work and cannot be adopted automatically.");
        }
        if (active &&
            (desiredLane is null || persistedMode is not null &&
                (!string.Equals(persistedMode, desiredMode, StringComparison.Ordinal) ||
                 persistedRequired != _transientOptions.Required ||
                 persistedTimeoutMinutes != _transientOptions.CandidateTimeoutMinutes)))
        {
            throw new InvalidOperationException(
                "Transient operating mode, required policy, or candidate timeout cannot change while durable transient state is active.");
        }
        if (allowIdleHistory && desiredMode == "off")
        {
            await TransientLanePressure.RetireDrainedHistoryAsync(connection, transaction, _utcNow(), cancellationToken)
                .ConfigureAwait(false);
        }
        using var upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = """
            INSERT INTO transient_runtime_policy(
                policy_key, mode, required, candidate_timeout_minutes, updated_unix_ms)
            VALUES (1, $mode, $required, $timeout, $now)
            ON CONFLICT(policy_key) DO UPDATE SET
                mode = excluded.mode,
                required = excluded.required,
                candidate_timeout_minutes = excluded.candidate_timeout_minutes,
                updated_unix_ms = excluded.updated_unix_ms;
            """;
        upsert.Parameters.AddWithValue("$mode", desiredMode);
        upsert.Parameters.AddWithValue("$required", _transientOptions.Required ? 1 : 0);
        upsert.Parameters.AddWithValue("$timeout", _transientOptions.CandidateTimeoutMinutes);
        upsert.Parameters.AddWithValue("$now", _utcNow().ToUnixTimeMilliseconds());
        await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task UpsertLaneDefinitionsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        CancellationToken cancellationToken)
    {
        foreach (var lane in laneDefinitions)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO capture_lane_definitions(
                    lane_name, enabled, required, ordered, policy_sha256, created_unix_ms, updated_unix_ms)
                VALUES ($lane, $enabled, $required, $ordered, $policy, $now, $now)
                ON CONFLICT(lane_name) DO UPDATE SET
                    enabled = excluded.enabled,
                    required = excluded.required,
                    ordered = excluded.ordered,
                    policy_sha256 = excluded.policy_sha256,
                    updated_unix_ms = excluded.updated_unix_ms;
                """;
            command.Parameters.AddWithValue("$lane", lane.Name);
            command.Parameters.AddWithValue("$enabled", lane.Enabled ? 1 : 0);
            command.Parameters.AddWithValue("$required", lane.Required ? 1 : 0);
            command.Parameters.AddWithValue("$ordered", lane.Ordered ? 1 : 0);
            command.Parameters.AddWithValue("$policy", lane.PolicySha256);
            command.Parameters.AddWithValue("$now", _utcNow().ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<long> ReadRawRowIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid captureId,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT raw_capture_row_id FROM raw_captures WHERE capture_id = $capture_id;";
        command.Parameters.AddWithValue("$capture_id", captureId.ToString("N"));
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ReadLastInsertRowIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT last_insert_rowid();";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task InsertLiveExecutionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rawRowId,
        RawIngressJournalEntry entry,
        ProcessingLiveExecutionSeed execution,
        CancellationToken cancellationToken)
    {
        if (execution.CaptureId != entry.CaptureId || execution.PrimaryArtifactId != entry.ArtifactId)
        {
            throw new RawIngressConflictException(
                "The live processing execution identity differs from the raw capture identity.");
        }
        var parsedManifest = CaptureContractJson.ParseManifest(entry.ManifestJson);
        if (!parsedManifest.IsValid || parsedManifest.Document?.Manifest.Descriptor is not { } currentDescriptor)
        {
            throw new InvalidDataException("The live processing execution source manifest is invalid.");
        }
        if (parsedManifest.Document.Manifest.CaptureGraphRevisionId is { } retainedRevision &&
            !string.Equals(retainedRevision, execution.Revision.State.RevisionId, StringComparison.Ordinal))
            throw new RawIngressConflictException("The live execution differs from the immutable sidecar graph binding.");
        var primaryInput = new ProcessingFrozenRawInput(
            rawRowId,
            0,
            currentDescriptor,
            entry.DescriptorSha256,
            entry.PayloadSha256,
            entry.PayloadRelativePath);
        var pinnedInputs = new Dictionary<long, ProcessingFrozenRawInput> { [rawRowId] = primaryInput };

        // Activation can advance while physical scene staging runs. Validate the selected immutable revision,
        // rather than asking whether it is still active; recovery must honor exactly the same sidecar binding.
        using (var active = connection.CreateCommand())
        {
            active.Transaction = transaction;
            active.CommandText = """
                SELECT COUNT(*)
                FROM processing_graph_revisions revision
                WHERE revision.revision_id = $revision
                  AND revision.validated_unix_ms IS NOT NULL
                  AND revision.definition_identity_sha256 = $definition
                  AND revision.shared_plan_identity_sha256 = $shared_plan
                  AND revision.local_plan_identity_sha256 = $local_plan;
                """;
            active.Parameters.AddWithValue("$revision", execution.Revision.State.RevisionId);
            active.Parameters.AddWithValue("$definition", execution.Revision.State.DefinitionIdentitySha256);
            active.Parameters.AddWithValue("$shared_plan", execution.Revision.State.SharedPlanIdentitySha256);
            active.Parameters.AddWithValue("$local_plan", execution.Revision.State.LocalPlanIdentitySha256);
            if (Convert.ToInt64(
                    await active.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture) != 1)
            {
                throw new ProcessingGraphStoreConflictException(
                    "The selected immutable processing graph revision is unavailable or differs from the capture binding.");
            }
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO processing_executions(
                    execution_id, execution_class, status, capture_id, primary_artifact_id,
                    graph_revision_id, definition_identity_sha256, shared_plan_identity_sha256,
                    local_plan_identity_sha256, frozen_plan_json, configuration_json,
                    trigger_kind, trigger_reference, priority, payload_bytes,
                    accepted_unix_ms, available_unix_ms, deadline_unix_ms, maximum_age_unix_ms,
                    allow_automatic_publication)
                VALUES ($execution, 'Live', 'Pending', $capture, $artifact,
                        $revision, $definition, $shared_plan, $local_plan, $frozen_plan, $configuration,
                        'capture', $trigger, 0, $bytes, $accepted, $available, $deadline, $maximum_age, 1);
                """;
            insert.Parameters.AddWithValue("$execution", execution.ExecutionId.ToString("N"));
            insert.Parameters.AddWithValue("$capture", execution.CaptureId.ToString("N"));
            insert.Parameters.AddWithValue("$artifact", execution.PrimaryArtifactId.ToString("N"));
            insert.Parameters.AddWithValue("$revision", execution.Revision.State.RevisionId);
            insert.Parameters.AddWithValue("$definition", execution.Revision.State.DefinitionIdentitySha256);
            insert.Parameters.AddWithValue("$shared_plan", execution.Revision.State.SharedPlanIdentitySha256);
            insert.Parameters.AddWithValue("$local_plan", execution.Revision.State.LocalPlanIdentitySha256);
            insert.Parameters.AddWithValue("$frozen_plan", execution.Revision.FrozenPlanJson);
            insert.Parameters.AddWithValue("$configuration", execution.ConfigurationJson);
            insert.Parameters.AddWithValue("$trigger", entry.CaptureSequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$bytes", entry.PayloadLength);
            insert.Parameters.AddWithValue("$accepted", execution.AcceptedUtc.ToUnixTimeMilliseconds());
            insert.Parameters.AddWithValue("$available", execution.AvailableUtc.ToUnixTimeMilliseconds());
            insert.Parameters.AddWithValue("$deadline", execution.DeadlineUtc.ToUnixTimeMilliseconds());
            insert.Parameters.AddWithValue("$maximum_age", execution.MaximumAgeUtc.ToUnixTimeMilliseconds());
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await SqliteCaptureProcessingStore.InitializeManifestLedgersAsync(connection, transaction, execution.ExecutionId,
            execution.Revision.Nodes.Select(static node => node.NodeId), cancellationToken).ConfigureAwait(false);
        foreach (var node in execution.Revision.Nodes)
        {
            using var insertNode = connection.CreateCommand();
            insertNode.Transaction = transaction;
            insertNode.CommandText = """
                INSERT INTO processing_execution_nodes(
                    execution_id, node_id, required, plan_sha256, shared_plan_node_identity_sha256,
                    dependencies_json, inputs_json, outputs_json, window_json, status)
                VALUES ($execution, $node, $required, $plan, $shared_node,
                        $dependencies, $inputs, $outputs, $window, 'Pending');
                """;
            insertNode.Parameters.AddWithValue("$execution", execution.ExecutionId.ToString("N"));
            insertNode.Parameters.AddWithValue("$node", node.NodeId);
            insertNode.Parameters.AddWithValue("$required", node.Required ? 1 : 0);
            insertNode.Parameters.AddWithValue("$plan", node.PlanSha256);
            insertNode.Parameters.AddWithValue("$shared_node", node.SharedPlanNodeIdentitySha256);
            insertNode.Parameters.AddWithValue("$dependencies", node.DependenciesJson);
            insertNode.Parameters.AddWithValue("$inputs", node.InputsJson);
            insertNode.Parameters.AddWithValue("$outputs", node.OutputsJson);
            insertNode.Parameters.AddWithValue("$window", (object?)node.WindowJson ?? DBNull.Value);
            await insertNode.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            // A live execution's derived window depends on outputs that later captures have not produced
            // yet at acceptance, so it is resolved and pinned when the consuming node executes.
            if (!node.DependenciesJson.Contains("$raw", StringComparison.Ordinal))
            {
                continue;
            }
            var frozenInputs = node.WindowJson is null
                ? [primaryInput]
                : await ProcessingRawWindowSelector.SelectAsync(
                    connection,
                    transaction,
                    currentDescriptor,
                    JsonSerializer.Deserialize<ProcessingGraphWindowRequirement>(
                        node.WindowJson, ProcessingSerializerOptions)
                        ?? throw new InvalidDataException($"Processing graph node '{node.NodeId}' has an invalid window."),
                    128,
                    cancellationToken).ConfigureAwait(false);
            for (var ordinal = 0; ordinal < frozenInputs.Count; ordinal++)
            {
                var frozen = frozenInputs[ordinal];
                using var insertInput = connection.CreateCommand();
                insertInput.Transaction = transaction;
                insertInput.CommandText = """
                    INSERT INTO processing_execution_inputs(
                        execution_id, node_id, input_ordinal, window_position, capture_id, artifact_id,
                        descriptor_sha256, payload_sha256, selected_flag)
                    VALUES ($execution, $node, $ordinal, $position, $capture, $artifact, $descriptor, $payload, 1);
                    """;
                insertInput.Parameters.AddWithValue("$execution", execution.ExecutionId.ToString("N"));
                insertInput.Parameters.AddWithValue("$node", node.NodeId);
                insertInput.Parameters.AddWithValue("$ordinal", ordinal);
                insertInput.Parameters.AddWithValue("$position", frozen.WindowPosition);
                insertInput.Parameters.AddWithValue("$capture", frozen.Descriptor.Capture.CaptureId.ToString("N"));
                insertInput.Parameters.AddWithValue("$artifact", frozen.Descriptor.Artifact.ArtifactId.ToString("N"));
                insertInput.Parameters.AddWithValue("$descriptor", frozen.DescriptorSha256);
                insertInput.Parameters.AddWithValue("$payload", frozen.PayloadSha256);
                await insertInput.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                pinnedInputs[frozen.RawCaptureRowId] = frozen;
            }
        }

        foreach (var frozen in pinnedInputs.Values)
        {
            using var pin = connection.CreateCommand();
            pin.Transaction = transaction;
            pin.CommandText = """
                INSERT INTO processing_execution_input_pins(
                    execution_id, raw_capture_row_id, artifact_id, released_flag)
                VALUES ($execution, $raw, $artifact, 0);
                UPDATE raw_captures SET retention_hold = 1 WHERE raw_capture_row_id = $raw;
                """;
            pin.Parameters.AddWithValue("$execution", execution.ExecutionId.ToString("N"));
            pin.Parameters.AddWithValue("$raw", frozen.RawCaptureRowId);
            pin.Parameters.AddWithValue("$artifact", frozen.Descriptor.Artifact.ArtifactId.ToString("N"));
            await pin.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task InsertContextAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rawRowId,
        byte[]? contextJson,
        string? contextSha256,
        CancellationToken cancellationToken) =>
        await InsertContextAsync(connection, transaction, rawRowId, contextJson, contextSha256, null, cancellationToken)
            .ConfigureAwait(false);

    private static async Task InsertContextAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rawRowId,
        byte[]? contextJson,
        string? contextSha256,
        string? predecessorContextSha256,
        CancellationToken cancellationToken)
    {
        if (contextJson is null || contextSha256 is null)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO capture_lane_contexts(raw_capture_row_id, context_json, context_sha256, context_source)
            VALUES ($raw, $json, $sha, 'capture')
            ON CONFLICT(raw_capture_row_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$raw", rawRowId);
        command.Parameters.AddWithValue("$json", contextJson);
        command.Parameters.AddWithValue("$sha", contextSha256);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        using var verify = connection.CreateCommand();
        verify.Transaction = transaction;
        verify.CommandText = "SELECT context_sha256 FROM capture_lane_contexts WHERE raw_capture_row_id = $raw AND context_source != 'manifest-fallback';";
        verify.Parameters.AddWithValue("$raw", rawRowId);
        var existing = Convert.ToString(
            await verify.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        // A sidecar-only recovery cannot recreate transient loop timing. Keep its descriptor-derived context;
        // the retry's immutable descriptor/payload were already checked, and must not overwrite frozen evidence.
        if (!string.IsNullOrEmpty(existing) && !string.Equals(existing, contextSha256, StringComparison.Ordinal) &&
            !string.Equals(existing, predecessorContextSha256, StringComparison.Ordinal))
        {
            throw new RawIngressConflictException("Capture lane context differs from the committed retry context.");
        }
    }

    private static async Task UpsertRecoveredContextAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rawRowId,
        byte[] contextJson,
        string contextSha256,
        bool manifestFallback,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO capture_lane_contexts(raw_capture_row_id, context_json, context_sha256, context_source)
            VALUES ($raw, $json, $sha, $source)
            ON CONFLICT(raw_capture_row_id) DO UPDATE SET
                context_json = excluded.context_json,
                context_sha256 = excluded.context_sha256,
                context_source = excluded.context_source;
            """;
        command.Parameters.AddWithValue("$raw", rawRowId);
        command.Parameters.AddWithValue("$json", contextJson);
        command.Parameters.AddWithValue("$sha", contextSha256);
        command.Parameters.AddWithValue("$source", manifestFallback ? "manifest-fallback" : "capture");
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<TransientLanePressure.IdleHistoryRetirementResult> InsertLaneWorkAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rawRowId,
        RawIngressJournalEntry entry,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        CancellationToken cancellationToken)
    {
        TransientLanePressure.IdleHistoryRetirementResult idleHistoryRetired = default;
        foreach (var lane in laneDefinitions)
        {
            if (!lane.Enabled)
            {
                continue;
            }

            var abandon = false;
            if (!lane.Required)
            {
                var pressure = await IsOptionalAtHardLimitAsync(
                    connection, transaction, lane.Name, entry.PayloadLength, entry.DurableIngressUtc, cancellationToken)
                    .ConfigureAwait(false);
                abandon = pressure.AtHardLimit;
                if (pressure.Retired.RetiredCount > 0)
                {
                    idleHistoryRetired = new TransientLanePressure.IdleHistoryRetirementResult(
                        idleHistoryRetired.RetiredCount + pressure.Retired.RetiredCount,
                        idleHistoryRetired.RetiredBytes + pressure.Retired.RetiredBytes);
                }
            }
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO capture_lane_work(
                    raw_capture_row_id, lane_name, agent_id, capture_sequence, required, ordered, state,
                    attempt_count, available_unix_ms, failure_reason, created_unix_ms, updated_unix_ms)
                VALUES ($raw, $lane, $agent_id, $capture_sequence, $required, $ordered, $state,
                        0, $available, $reason, $now, $now)
                ON CONFLICT(raw_capture_row_id, lane_name) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$raw", rawRowId);
            command.Parameters.AddWithValue("$lane", lane.Name);
            command.Parameters.AddWithValue("$agent_id", entry.AgentId);
            command.Parameters.AddWithValue("$capture_sequence", entry.CaptureSequence);
            command.Parameters.AddWithValue("$required", lane.Required ? 1 : 0);
            command.Parameters.AddWithValue("$ordered", lane.Ordered ? 1 : 0);
            command.Parameters.AddWithValue("$state", abandon ? "abandoned" : "pending");
            command.Parameters.AddWithValue("$available", entry.DurableIngressUtc.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$reason", abandon ? "optional-pressure" : DBNull.Value);
            command.Parameters.AddWithValue("$now", _utcNow().ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        return idleHistoryRetired;
    }

    internal async Task<IReadOnlyList<(string Lane, bool Required, string State)>> ReadLaneOutcomesAsync(
        Guid captureId,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.lane_name, w.required, w.state
            FROM capture_lane_work w
            JOIN raw_captures r ON r.raw_capture_row_id = w.raw_capture_row_id
            WHERE r.capture_id = $capture_id
            ORDER BY w.lane_name;
            """;
        command.Parameters.AddWithValue("$capture_id", captureId.ToString("N"));
        var outcomes = new List<(string Lane, bool Required, string State)>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            outcomes.Add((reader.GetString(0), reader.GetBoolean(1), reader.GetString(2)));
        }
        return outcomes;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "The query is selected from internal constant statements; lane values remain parameterized.")]
    private async Task<(bool AtHardLimit, TransientLanePressure.IdleHistoryRetirementResult Retired)> IsOptionalAtHardLimitAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string lane,
        long payloadLength,
        DateTimeOffset durableIngressUtc,
        CancellationToken cancellationToken)
    {
        var now = _utcNow();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var isTransient = string.Equals(lane, "transient", StringComparison.Ordinal);
        TransientLanePressure? projection = null;
        if (isTransient)
        {
            projection = await TransientLanePressure.ForSchemaAsync(command, cancellationToken).ConfigureAwait(false);
            projection.Configure(command, required: false);
        }
        else
        {
            command.CommandText = """
                SELECT COUNT(*), COALESCE(SUM(r.payload_length), 0), MIN(r.durable_ingress_unix_ms), 0,
                       (SELECT pressure_state FROM capture_lane_definitions WHERE lane_name = $lane)
                FROM capture_lane_work w
                JOIN raw_captures r ON r.raw_capture_row_id = w.raw_capture_row_id
                WHERE w.lane_name = $lane AND w.state IN ('pending', 'leased', 'retry_wait', 'quarantined');
                """;
            command.Parameters.AddWithValue("$lane", lane);
        }
        long count;
        long bytes;
        DateTimeOffset oldest;
        long quarantined;
        int prior;
        using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            count = reader.GetInt64(0);
            bytes = reader.GetInt64(1);
            oldest = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                ? durableIngressUtc
                : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2));
            quarantined = reader.GetInt64(3);
            prior = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                ? 0
                : reader.GetInt32(4);
        }

        var age = now - oldest;
        var nonByteHard = quarantined > 0 || count + 1 > _distributionOptions.OptionalMaximumPendingCount ||
                          age >= TimeSpan.FromMinutes(_distributionOptions.OptionalMaximumOldestAgeMinutes);
        var recovered = isTransient
            ? TransientLanePressure.IsRecovered(
                required: false,
                count,
                bytes,
                age,
                quarantined,
                _distributionOptions.OptionalMaximumPendingCount,
                _distributionOptions.OptionalMaximumPendingBytes,
                _distributionOptions.OptionalMaximumOldestAgeMinutes,
                _distributionOptions.PressureRecoveryPercent)
            : quarantined == 0 &&
              count * 100 < (long)_distributionOptions.OptionalMaximumPendingCount * _distributionOptions.PressureRecoveryPercent &&
              !CaptureLanePressureMath.IsAtOrAbovePercentage(
                  bytes,
                  _distributionOptions.OptionalMaximumPendingBytes,
                  _distributionOptions.PressureRecoveryPercent) &&
              age.TotalMinutes * 100 < (double)_distributionOptions.OptionalMaximumOldestAgeMinutes * _distributionOptions.PressureRecoveryPercent;

        TransientLanePressure.IdleHistoryRetirementResult retired = default;
        if (isTransient &&
            ReferenceEquals(projection, TransientLanePressure.WithHistory) &&
            !nonByteHard &&
            !(prior == 2 && !recovered) &&
            count == 0 &&
            CaptureLanePressureMath.ExceedsAfterAdding(
                bytes, payloadLength, _distributionOptions.OptionalMaximumPendingBytes) &&
            TransientLanePressure.CanCausalWindowFit(
                payloadLength, _distributionOptions.OptionalMaximumPendingBytes))
        {
            retired = await TransientLanePressure.RetireIdleOversizedHistoryAsync(
                connection,
                transaction,
                bytes,
                payloadLength,
                _distributionOptions.OptionalMaximumPendingBytes,
                now,
                cancellationToken).ConfigureAwait(false);
            if (retired.RetiredCount > 0)
            {
                using var recheck = connection.CreateCommand();
                recheck.Transaction = transaction;
                projection.Configure(recheck, required: false);
                using var recheckReader = await recheck.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await recheckReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                count = recheckReader.GetInt64(0);
                bytes = recheckReader.GetInt64(1);
                oldest = await recheckReader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                    ? durableIngressUtc
                    : DateTimeOffset.FromUnixTimeMilliseconds(recheckReader.GetInt64(2));
                quarantined = recheckReader.GetInt64(3);
                age = now - oldest;
                recovered = TransientLanePressure.IsRecovered(
                    required: false,
                    count,
                    bytes,
                    age,
                    quarantined,
                    _distributionOptions.OptionalMaximumPendingCount,
                    _distributionOptions.OptionalMaximumPendingBytes,
                    _distributionOptions.OptionalMaximumOldestAgeMinutes,
                    _distributionOptions.PressureRecoveryPercent);
            }
        }
        var hard = quarantined > 0 || count + 1 > _distributionOptions.OptionalMaximumPendingCount ||
                   CaptureLanePressureMath.ExceedsAfterAdding(
                       bytes, payloadLength, _distributionOptions.OptionalMaximumPendingBytes) ||
                   age >= TimeSpan.FromMinutes(_distributionOptions.OptionalMaximumOldestAgeMinutes);
        var warning = count * 100 >= (long)_distributionOptions.OptionalMaximumPendingCount * _distributionOptions.PressureRecoveryPercent ||
                      CaptureLanePressureMath.IsAtOrAbovePercentage(
                          bytes,
                          _distributionOptions.OptionalMaximumPendingBytes,
                          _distributionOptions.PressureRecoveryPercent);
        var next = hard || prior == 2 && !recovered ? 2 : warning ? 1 : 0;
        using var updatePressure = connection.CreateCommand();
        updatePressure.Transaction = transaction;
        updatePressure.CommandText = "UPDATE capture_lane_definitions SET pressure_state = $pressure WHERE lane_name = $lane;";
        updatePressure.Parameters.AddWithValue("$pressure", next);
        updatePressure.Parameters.AddWithValue("$lane", lane);
        await updatePressure.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return (next == 2, retired);
    }

    internal Task<RawIngressOutcome> RecoverAsync(RawIngressJournalEntry entry, CancellationToken cancellationToken)
        => RecoverAsync(entry, DefaultLaneDefinitions, cancellationToken);

    internal Task<RawIngressOutcome> RecoverAsync(
        RawIngressJournalEntry entry,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        CancellationToken cancellationToken,
        RecoveredCenteredAdmission? centered = null)
        => TrackTransactionAsync("recovery", () => RecoverCoreAsync(entry, laneDefinitions, centered, cancellationToken));

    private async Task<RawIngressOutcome> RecoverCoreAsync(
        RawIngressJournalEntry entry,
        IReadOnlyList<CaptureLaneDefinition> laneDefinitions,
        RecoveredCenteredAdmission? centered,
        CancellationToken cancellationToken)
    {
        if ((entry.CenteredExposure is null) != (centered is null))
            throw new InvalidDataException("Centered recovery requires the exact frozen live execution and lane context.");
        using var integrity = DeploymentLocation.RetainedIntegrityLedger.BeginJournal(_databasePath, entry.CaptureId.ToString("N"), entry.ManifestJson);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = BeginImmediate(connection);
        var claims = await ReadClaimsAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
        await VerifyCenteredRequestAsync(connection, transaction, entry, centered?.RequestedSetpoint,
            allowUnbound: claims.Count == 0, cancellationToken).ConfigureAwait(false);
        if (claims.Count > 0)
        {
            if (claims.Count == 1 && IsExact(claims[0], entry))
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return RawIngressOutcome.Existing;
            }
            throw new RawIngressConflictException("Recovered raw evidence conflicts with committed immutable identity.");
        }

        using (var existingAssignment = connection.CreateCommand())
        {
            existingAssignment.Transaction = transaction;
            existingAssignment.CommandText = """
                SELECT capture_id, raw_artifact_id, agent_id, capture_sequence
                FROM raw_capture_assignments
                WHERE capture_id = $capture_id OR raw_artifact_id = $artifact_id
                   OR (agent_id = $agent_id AND capture_sequence = $capture_sequence);
                """;
            existingAssignment.Parameters.AddWithValue("$capture_id", entry.CaptureId.ToString("N"));
            existingAssignment.Parameters.AddWithValue("$artifact_id", entry.ArtifactId.ToString("N"));
            existingAssignment.Parameters.AddWithValue("$agent_id", entry.AgentId);
            existingAssignment.Parameters.AddWithValue("$capture_sequence", entry.CaptureSequence);
            using var reader = await existingAssignment.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) &&
                (Guid.ParseExact(reader.GetString(0), "N") != entry.CaptureId ||
                 Guid.ParseExact(reader.GetString(1), "N") != entry.ArtifactId ||
                 !string.Equals(reader.GetString(2), entry.AgentId, StringComparison.Ordinal) ||
                 reader.GetInt64(3) != entry.CaptureSequence))
            {
                throw new RawIngressConflictException("Recovered raw evidence conflicts with its reserved identity assignment.");
            }
        }

        using (var sequence = connection.CreateCommand())
        {
            sequence.Transaction = transaction;
            sequence.CommandText = """
                INSERT INTO raw_capture_sequences(agent_id, last_sequence)
                VALUES ($agent_id, $capture_sequence)
                ON CONFLICT(agent_id) DO UPDATE SET last_sequence = MAX(last_sequence, excluded.last_sequence);
                """;
            sequence.Parameters.AddWithValue("$agent_id", entry.AgentId);
            sequence.Parameters.AddWithValue("$capture_sequence", entry.CaptureSequence);
            await sequence.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        using (var assignment = connection.CreateCommand())
        {
            assignment.Transaction = transaction;
            assignment.CommandText = """
                INSERT INTO raw_capture_assignments(capture_id, raw_artifact_id, agent_id, capture_sequence)
                VALUES ($capture_id, $artifact_id, $agent_id, $capture_sequence)
                ON CONFLICT(capture_id) DO NOTHING;
                """;
            assignment.Parameters.AddWithValue("$capture_id", entry.CaptureId.ToString("N"));
            assignment.Parameters.AddWithValue("$artifact_id", entry.ArtifactId.ToString("N"));
            assignment.Parameters.AddWithValue("$agent_id", entry.AgentId);
            assignment.Parameters.AddWithValue("$capture_sequence", entry.CaptureSequence);
            await assignment.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = InsertCaptureSql;
            AddEntryParameters(insert, entry);
            insert.Parameters.AddWithValue("$committed", _utcNow().ToUniversalTime().ToUnixTimeMilliseconds());
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        var recoveredRowId = await ReadLastInsertRowIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (usesSilo)
            await TrackSiloAdmissionAsync(connection, transaction, recoveredRowId, entry, cancellationToken).ConfigureAwait(false);
        var idleHistoryRetired = await InsertLaneWorkAsync(
            connection, transaction, recoveredRowId, entry, laneDefinitions, cancellationToken).ConfigureAwait(false);
        if (centered is not null)
        {
            await InsertContextAsync(connection, transaction, recoveredRowId, centered.ContextJson,
                centered.ContextSha256, cancellationToken).ConfigureAwait(false);
            await InsertLiveExecutionAsync(connection, transaction, recoveredRowId, entry,
                centered.Execution, cancellationToken).ConfigureAwait(false);
        }
        await BindCenteredAdmissionAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
        var centeredProductPublished = centered is not null &&
            await SqliteCaptureProcessingStore.PublishMissingCenteredLinearAsync(
                connection, transaction, centered.Execution.ExecutionId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogIdleHistoryRetirementIfNeeded(idleHistoryRetired, entry.PayloadLength);
        if (centeredProductPublished) centeredProductChanges?.NotifyCommitted();
        await NotifyCenteredAdmissionCommittedAsync(connection, entry).ConfigureAwait(false);
        return RawIngressOutcome.Committed;
    }

    internal Task MarkEvidenceFailureAsync(
        Guid captureId,
        string state,
        string reason,
        CancellationToken cancellationToken)
        => TrackWriteAsync(
            "evidence-state",
            () => MarkEvidenceFailureCoreAsync(captureId, state, reason, cancellationToken));

    private async Task MarkEvidenceFailureCoreAsync(
        Guid captureId,
        string state,
        string reason,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE raw_captures
            SET state = $state, failure_reason = $reason, retention_hold = 1
            WHERE capture_id = $capture_id;
            """;
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$capture_id", captureId.ToString("N"));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Raw ingress evidence failure did not identify exactly one capture.");
        }
    }

    internal async Task<(long QuarantineCount, long QuarantineBytes, long FailureCount)> ReadHealthTotalsAsync(
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM raw_ingress_reconciliation WHERE outcome = 'quarantined'),
                (SELECT COALESCE(SUM(observed_bytes), 0) FROM raw_ingress_reconciliation WHERE outcome = 'quarantined'),
                (SELECT COUNT(*) FROM raw_captures raw WHERE state IN ('missing_evidence', 'quarantined')
                    AND NOT EXISTS (SELECT 1 FROM raw_capture_stage_events disposition
                        WHERE disposition.raw_capture_row_id = raw.raw_capture_row_id
                          AND disposition.stage_key = 'raw-evidence-written-off'));
            """;
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    internal Task PlanQuarantineAsync(
        RawIngressPlannedQuarantine operation,
        CancellationToken cancellationToken)
        => TrackWriteAsync("reconciliation-plan", () => PlanQuarantineCoreAsync(operation, cancellationToken));

    private async Task PlanQuarantineCoreAsync(
        RawIngressPlannedQuarantine operation,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raw_ingress_reconciliation(
                evidence_key, source_relative_path, companion_relative_path, quarantine_relative_path,
                outcome, reason, operation_state, observed_bytes, observed_unix_ms, completed_unix_ms)
            VALUES ($key, $source, $companion, $quarantine, 'quarantined', $reason, 'planned', $bytes, $observed, NULL);
            """;
        command.Parameters.AddWithValue("$key", operation.EvidenceKey);
        command.Parameters.AddWithValue("$source", operation.SourceRelativePath);
        command.Parameters.AddWithValue("$companion", (object?)operation.CompanionRelativePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$quarantine", operation.QuarantineRelativePath);
        command.Parameters.AddWithValue("$reason", operation.Reason);
        command.Parameters.AddWithValue("$bytes", operation.ObservedBytes);
        command.Parameters.AddWithValue("$observed", _utcNow().ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task PlanCleanupAsync(
        string evidenceKey,
        string sourceRelativePath,
        long observedBytes,
        CancellationToken cancellationToken)
        => TrackWriteAsync(
            "reconciliation-plan",
            () => PlanCleanupCoreAsync(evidenceKey, sourceRelativePath, observedBytes, cancellationToken));

    private async Task PlanCleanupCoreAsync(
        string evidenceKey,
        string sourceRelativePath,
        long observedBytes,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raw_ingress_reconciliation(
                evidence_key, source_relative_path, companion_relative_path, quarantine_relative_path,
                outcome, reason, operation_state, observed_bytes, observed_unix_ms, completed_unix_ms)
            VALUES ($key, $source, NULL, NULL, 'cleaned', 'stale-temporary', 'planned', $bytes, $observed, NULL);
            """;
        command.Parameters.AddWithValue("$key", evidenceKey);
        command.Parameters.AddWithValue("$source", sourceRelativePath);
        command.Parameters.AddWithValue("$bytes", observedBytes);
        command.Parameters.AddWithValue("$observed", _utcNow().ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<KeyValuePair<string, string>>> ReadPlannedCleanupsAsync(
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT evidence_key, source_relative_path
            FROM raw_ingress_reconciliation
            WHERE outcome = 'cleaned' AND operation_state = 'planned'
            ORDER BY reconciliation_id;
            """;
        var operations = new List<KeyValuePair<string, string>>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            operations.Add(new KeyValuePair<string, string>(reader.GetString(0), reader.GetString(1)));
        }
        return operations;
    }

    internal async Task<IReadOnlyList<RawIngressPlannedQuarantine>> ReadPlannedQuarantinesAsync(
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT plan.evidence_key, plan.source_relative_path, plan.companion_relative_path,
                   plan.quarantine_relative_path, plan.reason, plan.observed_bytes, raw.capture_id
            FROM raw_ingress_reconciliation plan
            LEFT JOIN raw_captures raw
                ON raw.payload_relative_path IN (plan.source_relative_path, plan.companion_relative_path)
                OR raw.sidecar_relative_path IN (plan.source_relative_path, plan.companion_relative_path)
            WHERE plan.outcome = 'quarantined' AND plan.operation_state = 'planned'
            ORDER BY plan.reconciliation_id;
            """;
        var operations = new List<RawIngressPlannedQuarantine>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // The plan's durable source paths reference the capture's unique, immutable evidence paths.
            // Recover that association even when a crash already moved either or both source files.
            if (operations.Count > 0 && operations[^1].EvidenceKey == reader.GetString(0))
                throw new InvalidDataException("A planned raw ingress quarantine references multiple captures.");
            operations.Add(new RawIngressPlannedQuarantine(
                reader.GetString(0),
                reader.GetString(1),
                await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5),
                await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : Guid.ParseExact(reader.GetString(6), "N")));
        }
        return operations;
    }

    internal Task CompleteReconciliationAsync(string evidenceKey, CancellationToken cancellationToken)
        => TrackWriteAsync("reconciliation-complete", () => CompleteReconciliationCoreAsync(evidenceKey, cancellationToken));

    private async Task CompleteReconciliationCoreAsync(string evidenceKey, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE raw_ingress_reconciliation
            SET operation_state = 'completed', completed_unix_ms = $completed
            WHERE evidence_key = $key AND operation_state = 'planned';
            """;
        command.Parameters.AddWithValue("$key", evidenceKey);
        command.Parameters.AddWithValue("$completed", _utcNow().ToUnixTimeMilliseconds());
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Planned raw ingress reconciliation operation was not completed exactly once.");
        }
    }

    internal async Task CheckpointAsync(CancellationToken cancellationToken)
    {
        var started = CameraAgentWorkloadTelemetry.Start();
        var outcome = CameraAgentWorkloadTelemetry.Outcome.Failure;
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new IOException("Raw ingress WAL checkpoint could not complete without a busy writer.");
            }
            if (reader.GetInt32(0) != 0)
            {
                outcome = CameraAgentWorkloadTelemetry.Outcome.Busy;
                throw new IOException("Raw ingress WAL checkpoint could not complete without a busy writer.");
            }
            // PASSIVE can return OK with unread WAL frames that a reader still pins.
            outcome = reader.GetInt32(2) < reader.GetInt32(1)
                ? CameraAgentWorkloadTelemetry.Outcome.Incomplete
                : CameraAgentWorkloadTelemetry.Outcome.Success;
            _checkpointRecorder?.Invoke(true);
        }
        catch (Exception exception)
        {
            _checkpointRecorder?.Invoke(false);
            if (outcome != CameraAgentWorkloadTelemetry.Outcome.Busy)
                outcome = ClassifySqliteFailure(exception);
            throw;
        }
        finally
        {
            CameraAgentWorkloadTelemetry.Record(started, CameraAgentWorkloadTelemetry.Operation.SqliteCheckpoint, outcome);
        }
    }

    internal static CameraAgentWorkloadTelemetry.Outcome ClassifySqliteFailure(Exception exception) => exception switch
    {
        OperationCanceledException => CameraAgentWorkloadTelemetry.Outcome.Cancelled,
        SqliteException { SqliteErrorCode: 5 } => CameraAgentWorkloadTelemetry.Outcome.Busy,
        SqliteException { SqliteErrorCode: 6 } => CameraAgentWorkloadTelemetry.Outcome.Locked,
        _ => CameraAgentWorkloadTelemetry.Outcome.Failure
    };

    private async Task<T> TrackTransactionAsync<T>(string operation, Func<Task<T>> transaction)
    {
        var started = CameraAgentWorkloadTelemetry.Start();
        var outcome = CameraAgentWorkloadTelemetry.Outcome.Success;
        try
        {
            var result = await transaction().ConfigureAwait(false);
            _transactionRecorder?.Invoke(operation, true);
            return result;
        }
        catch (Exception exception)
        {
            outcome = ClassifySqliteFailure(exception);
            _transactionRecorder?.Invoke(operation, false);
            throw;
        }
        finally
        {
            CameraAgentWorkloadTelemetry.Record(started, CameraAgentWorkloadTelemetry.Operation.SqliteWrite, outcome);
        }
    }

    private async Task TrackWriteAsync(string operation, Func<Task> transaction)
    {
        var started = CameraAgentWorkloadTelemetry.Start();
        var outcome = CameraAgentWorkloadTelemetry.Outcome.Success;
        try
        {
            await transaction().ConfigureAwait(false);
            _transactionRecorder?.Invoke(operation, true);
        }
        catch (Exception exception)
        {
            outcome = ClassifySqliteFailure(exception);
            _transactionRecorder?.Invoke(operation, false);
            throw;
        }
        finally
        {
            CameraAgentWorkloadTelemetry.Record(started, CameraAgentWorkloadTelemetry.Operation.SqliteWrite, outcome);
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = await OpenUnconfiguredAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ConfigureConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await Sqlite.SqliteConnectionConfigurationGate.TryDisposeAfterFailureAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<SqliteConnection> OpenUnconfiguredAsync(CancellationToken cancellationToken)
    {
        EnsureDatabaseFilesArePhysical();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = _busyTimeoutSeconds
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            EnsureDatabaseFilesArePhysical();
            return connection;
        }
        catch
        {
            await Sqlite.SqliteConnectionConfigurationGate.TryDisposeAfterFailureAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(long Version, long ApplicationId, long SchemaObjectCount)> InspectExistingDatabaseAsync(
        CancellationToken cancellationToken)
    {
        return await SqliteInspectionSnapshot.InspectAsync(
            _databasePath,
            _busyTimeoutSeconds,
            EnsureDatabaseFilesArePhysical,
            async (connection, token) =>
            {
                var version = await ExecuteScalarLongAsync(
                    connection, "PRAGMA user_version;", token).ConfigureAwait(false);
                var schemaObjectCount = await ExecuteScalarLongAsync(
                    connection,
                    "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*';",
                    token).ConfigureAwait(false);
                var applicationId = await ExecuteScalarLongAsync(
                    connection, "PRAGMA application_id;", token).ConfigureAwait(false);
                if (version == CurrentSchemaVersion && applicationId == ApplicationId)
                    await SqliteCaptureProcessingStore.ValidateExistingProcessingVersionAsync(connection, token).ConfigureAwait(false);
                return (version, applicationId, schemaObjectCount);
            },
            _inspectionSourceOpenedSeam,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ConfigureConnectionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await Sqlite.SqliteConnectionConfigurationGate.RunAsync(async () =>
        {
            Sqlite.SqliteHashFunctions.RegisterSha256(connection);
            await ExecuteNonQueryAsync(connection, null, $"PRAGMA busy_timeout = {_busyTimeoutSeconds * 1000};", cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, null, "PRAGMA foreign_keys = ON;", cancellationToken).ConfigureAwait(false);
            var journalMode = await ExecuteScalarStringAsync(connection, "PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);
            if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Raw ingress SQLite journal could not enter WAL mode.");
            }
            await ExecuteNonQueryAsync(connection, null, "PRAGMA synchronous = FULL;", cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, null, "PRAGMA wal_autocheckpoint = 1000;", cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private void EnsureDatabaseFilesArePhysical()
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(_databasePath)!)!;
        RawIngressFileStore.EnsureNoSymbolicLinks(root, _databasePath);
        RawIngressFileStore.EnsureNoSymbolicLinks(root, string.Concat(_databasePath, "-wal"));
        RawIngressFileStore.EnsureNoSymbolicLinks(root, string.Concat(_databasePath, "-shm"));
        RawIngressFileStore.EnsureNoSymbolicLinks(root, string.Concat(_databasePath, "-journal"));
    }

    private SqliteTransaction BeginImmediate(SqliteConnection connection)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
#pragma warning disable CA1849 // Microsoft.Data.Sqlite exposes immediate transactions only through the synchronous overload.
            return connection.BeginTransaction(deferred: false);
#pragma warning restore CA1849
        }
        finally
        {
            _lockWaitRecorder?.Invoke(System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }
    }

    private static async Task VerifyConnectionSettingsAsync(
        SqliteConnection connection,
        int busyTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        var synchronous = await ExecuteScalarLongAsync(connection, "PRAGMA synchronous;", cancellationToken).ConfigureAwait(false);
        var foreignKeys = await ExecuteScalarLongAsync(connection, "PRAGMA foreign_keys;", cancellationToken).ConfigureAwait(false);
        var busyTimeout = await ExecuteScalarLongAsync(connection, "PRAGMA busy_timeout;", cancellationToken).ConfigureAwait(false);
        var autoCheckpoint = await ExecuteScalarLongAsync(connection, "PRAGMA wal_autocheckpoint;", cancellationToken).ConfigureAwait(false);
        if (synchronous != 2 || foreignKeys != 1 || busyTimeout != busyTimeoutSeconds * 1000L || autoCheckpoint != 1000)
        {
            throw new InvalidDataException("Raw ingress SQLite connection settings do not match the durability policy.");
        }
    }

    private static async Task<List<RawIngressJournalEntry>> ReadClaimsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RawIngressJournalEntry entry,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT agent_id, capture_sequence, capture_id, raw_artifact_id,
                   descriptor_sha256, manifest_sha256, payload_sha256, payload_length,
                   payload_relative_path, sidecar_relative_path, manifest_json,
                   exposure_started_unix_ms, durable_ingress_unix_ms, state, retention_hold, evidence_origin
            FROM raw_captures
            WHERE capture_id = $capture_id
               OR raw_artifact_id = $artifact_id
               OR descriptor_sha256 = $descriptor_sha256
               OR payload_relative_path = $payload_path
               OR sidecar_relative_path = $sidecar_path;
            """;
        AddEntryParameters(command, entry);
        var claims = new List<RawIngressJournalEntry>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            claims.Add(ReadEntry(reader));
        }
        return claims;
    }

    private static RawIngressJournalEntry ReadEntry(SqliteDataReader reader)
        => new(
            reader.GetString(0), reader.GetInt64(1), Guid.ParseExact(reader.GetString(2), "N"),
            Guid.ParseExact(reader.GetString(3), "N"), reader.GetString(4), reader.GetString(5),
            reader.GetString(6), reader.GetInt64(7), reader.GetString(8), reader.GetString(9),
            (byte[])reader[10], DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(11)),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(12)), reader.GetString(13), reader.GetBoolean(14),
            Enum.Parse<GalleryEvidenceOrigin>(reader.GetString(15)));

    private static bool IsExact(RawIngressJournalEntry left, RawIngressJournalEntry right)
        => left == right ||
           left.AgentId == right.AgentId && left.CaptureSequence == right.CaptureSequence &&
           left.CaptureId == right.CaptureId && left.ArtifactId == right.ArtifactId &&
           left.DescriptorSha256 == right.DescriptorSha256 && left.ManifestSha256 == right.ManifestSha256 &&
           left.PayloadSha256 == right.PayloadSha256 && left.PayloadLength == right.PayloadLength &&
           left.PayloadRelativePath == right.PayloadRelativePath && left.SidecarRelativePath == right.SidecarRelativePath &&
           left.ManifestJson.AsSpan().SequenceEqual(right.ManifestJson) &&
           left.ExposureStartedUtc == right.ExposureStartedUtc && left.DurableIngressUtc == right.DurableIngressUtc &&
            left.State == right.State && left.EvidenceOrigin == right.EvidenceOrigin;

    private static void AddEntryParameters(SqliteCommand command, RawIngressJournalEntry entry)
    {
        command.Parameters.AddWithValue("$capture_id", entry.CaptureId.ToString("N"));
        command.Parameters.AddWithValue("$artifact_id", entry.ArtifactId.ToString("N"));
        command.Parameters.AddWithValue("$agent_id", entry.AgentId);
        command.Parameters.AddWithValue("$capture_sequence", entry.CaptureSequence);
        command.Parameters.AddWithValue("$descriptor_sha256", entry.DescriptorSha256);
        command.Parameters.AddWithValue("$manifest_sha256", entry.ManifestSha256);
        command.Parameters.AddWithValue("$payload_sha256", entry.PayloadSha256);
        command.Parameters.AddWithValue("$payload_length", entry.PayloadLength);
        command.Parameters.AddWithValue("$payload_path", entry.PayloadRelativePath);
        command.Parameters.AddWithValue("$sidecar_path", entry.SidecarRelativePath);
        command.Parameters.AddWithValue("$manifest_json", entry.ManifestJson);
        command.Parameters.AddWithValue("$exposure_started", entry.ExposureStartedUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$durable_ingress", entry.DurableIngressUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$state", entry.State);
        command.Parameters.AddWithValue("$evidence_origin", entry.EvidenceOrigin.ToString());
    }

    private static async Task<long> ExecuteScalarLongAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
        => Convert.ToInt64(await ExecuteScalarAsync(connection, sql, cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<string> ExecuteScalarStringAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
        => Convert.ToString(await ExecuteScalarAsync(connection, sql, cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Only the internal constant schema statements are executed.")]
    private static Dictionary<string, string> CreateCanonicalSchemaDefinitions()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        foreach (var sql in new[]
                 {
                     SchemaSql, StageEventSchemaSql, TransientSchemaSql, TransientRuntimeOperationsSchemaSql,
                     CaptureScheduleSchemaSql, CalibrationLibrarySchemaSql, NamedProfileSchemaSql, CenteredSchemaSql, SiloAdmissionSql
                 })
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        return ReadSchemaDefinitions(connection);
    }

    private static InvalidOperationException UnsupportedSchema(long version, long applicationId)
        => new($"Raw ingress SQLite schema {version} is unsupported (application ID {applicationId}); fresh install required.");

    internal static async Task ValidateIdentityAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT (SELECT user_version FROM pragma_user_version), (SELECT application_id FROM pragma_application_id);
            """;
        using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await rows.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (rows.GetInt64(0) != CurrentSchemaVersion || rows.GetInt64(1) != ApplicationId)
            throw UnsupportedSchema(rows.GetInt64(0), rows.GetInt64(1));
    }

    internal static async Task ValidateCanonicalSchemaDefinitionsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await ValidateIdentityAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var expectedDefinitions = CanonicalSchemaDefinitions.Value;
        var actual = await ReadSchemaDefinitionsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (expectedDefinitions.Any(expected =>
                !actual.TryGetValue(expected.Key, out var definition) ||
                !string.Equals(definition, expected.Value, StringComparison.Ordinal)) ||
            actual.Any(item => !expectedDefinitions.ContainsKey(item.Key) && !SharedSchemaObjectNames.Contains(item.Key) &&
                !SqliteCaptureProcessingStore.IsReadPerformanceIndex(item.Key, item.Value)))
        {
            throw new InvalidDataException(
                $"Raw ingress SQLite schema is not the canonical schema {CurrentSchemaVersion} definition; fresh install required.");
        }
    }

    private static async Task<Dictionary<string, string>> ReadSchemaDefinitionsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        using var command = CreateSchemaDefinitionCommand(connection, transaction);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            definitions.Add(reader.GetString(1), ReadSchemaDefinitionRow(reader));
        }
        return definitions;
    }

    private static Dictionary<string, string> ReadSchemaDefinitions(SqliteConnection connection)
    {
        using var command = CreateSchemaDefinitionCommand(connection, null);
        using var reader = command.ExecuteReader();
        var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            definitions.Add(reader.GetString(1), ReadSchemaDefinitionRow(reader));
        }
        return definitions;
    }

    private static SqliteCommand CreateSchemaDefinitionCommand(
        SqliteConnection connection,
        SqliteTransaction? transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT type, name, tbl_name, sql
            FROM sqlite_schema
            WHERE name NOT GLOB 'sqlite_*'
            ORDER BY type, name;
            """;
        return command;
    }

    private static string ReadSchemaDefinitionRow(SqliteDataReader reader)
    {
        var definition = new System.Text.StringBuilder();
        foreach (var ordinal in new[] { 0, 2 })
        {
            var value = reader.GetString(ordinal);
            definition.Append(value.Length).Append(':').Append(value);
        }
        var sql = NormalizeSchemaSql(reader.GetString(3));
        definition.Append(sql.Length).Append(':').Append(sql);
        return definition.ToString();
    }

    internal static string NormalizeSchemaSql(string sql)
    {
        var tokens = new List<string>();
        for (var index = 0; index < sql.Length;)
        {
            if (char.IsWhiteSpace(sql[index]))
            {
                index++;
                continue;
            }
            if (sql[index] is '\'' or '"' or '`' or '[')
            {
                var start = index;
                var closing = sql[index] == '[' ? ']' : sql[index];
                index++;
                while (index < sql.Length)
                {
                    if (sql[index] != closing)
                    {
                        index++;
                        continue;
                    }
                    index++;
                    if (index < sql.Length && sql[index] == closing)
                    {
                        index++;
                        continue;
                    }
                    break;
                }
                tokens.Add(sql[start..index]);
                continue;
            }
            if (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$')
            {
                var start = index++;
                while (index < sql.Length &&
                       (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$'))
                {
                    index++;
                }
                tokens.Add(sql[start..index].ToUpperInvariant());
                continue;
            }
            tokens.Add(sql[index++].ToString());
        }

        var normalized = new System.Text.StringBuilder();
        for (var index = 0; index < tokens.Count; index++)
        {
            if (index + 2 < tokens.Count &&
                tokens[index] == "IF" && tokens[index + 1] == "NOT" && tokens[index + 2] == "EXISTS")
            {
                index += 2;
                continue;
            }
            normalized.Append(tokens[index].Length).Append(':').Append(tokens[index]);
        }
        return normalized.ToString();
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Only internal constant schema and PRAGMA statements are passed to this helper.")]
    private static async Task<object?> ExecuteScalarAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task VerifyColumnsAsync(
        SqliteConnection connection,
        string table,
        string expected,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(name, ',') FROM pragma_table_info($table);";
        command.Parameters.AddWithValue("$table", table);
        var actual = Convert.ToString(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Raw ingress SQLite table '{table}' has unexpected columns.");
        }
    }

    private static async Task VerifyIndexAsync(
        SqliteConnection connection,
        string index,
        string expected,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(name, ',') FROM pragma_index_info($index);";
        command.Parameters.AddWithValue("$index", index);
        var actual = Convert.ToString(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Raw ingress SQLite index '{index}' has unexpected columns.");
        }
    }

    private static async Task VerifyPartialUniqueIndexAsync(
        SqliteConnection connection,
        string table,
        string index,
        string expectedPredicate,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT "unique", partial,
                   (SELECT sql FROM sqlite_master WHERE type = 'index' AND name = $index)
            FROM pragma_index_list($table) WHERE name = $index;
            """;
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$index", index);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
            reader.GetInt32(0) != 1 || reader.GetInt32(1) != 1 ||
            !reader.GetString(2).Contains(expectedPredicate, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Raw ingress SQLite index '{index}' is not the expected partial unique index.");
        }
    }

    private static async Task VerifyTransientRuntimeOperationSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        using (var table = connection.CreateCommand())
        {
            table.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'transient_runtime_operations';";
            var sql = Convert.ToString(
                await table.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture);
            string[] requiredFragments =
            [
                "STRICT", "idempotency_key TEXT NOT NULL UNIQUE", "length(idempotency_key) BETWEEN 1 AND 128",
                "length(agent_id) BETWEEN 1 AND 128", "capture_sequence > 0", "length(capture_id) = 32",
                "length(artifact_id) = 32", "length(manifest_sha256) = 64", "length(payload_sha256) = 64",
                "length(processing_profile_sha256) = 64", "mode IN ('edge', 'hybrid')", "required IN (0, 1)",
                "expected_outer_lane_state = 'completed'", "expected_work_state = 'quarantined'",
                "expected_frame_state = 'quarantined'", "length(expected_failure_reason) BETWEEN 1 AND 128",
                "length(deployment_run_id) BETWEEN 1 AND 128", "length(inventory_sha256) = 64",
                "inventory_sha256 NOT GLOB '*[^0-9A-F]*'", "legacy_ownership_externally_established = 1",
                "action = 'abandon'", "length(actor) BETWEEN 1 AND 128", "length(reason_code) BETWEEN 1 AND 64",
                "result_state = 'abandoned'", "length(receipt_identity_sha256) = 64",
                "receipt_identity_sha256 NOT GLOB '*[^0-9A-F]*'"
            ];
            var missing = sql is null
                ? requiredFragments
                : requiredFragments.Where(fragment =>
                    !sql.Contains(fragment, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (missing.Length > 0)
            {
                throw new InvalidDataException(
                    $"Transient runtime operation table definition is malformed ({string.Join(", ", missing)}).");
            }
        }
        using (var foreignKeys = connection.CreateCommand())
        {
            foreignKeys.CommandText = """
                SELECT group_concat("from" || '>' || "table" || '.' || "to", ',')
                FROM (SELECT "from", "table", "to" FROM pragma_foreign_key_list('transient_runtime_operations') ORDER BY "from");
                """;
            var actual = Convert.ToString(
                await foreignKeys.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture);
            if (!string.Equals(
                    actual,
                    "lane_work_id>transient_capture_work.lane_work_id,outer_lane_work_id>capture_lane_work.work_id,raw_capture_row_id>raw_captures.raw_capture_row_id",
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException("Transient runtime operation foreign keys are malformed.");
            }
        }
        using (var unique = connection.CreateCommand())
        {
            unique.CommandText = """
                SELECT COUNT(*) FROM pragma_index_list('transient_runtime_operations') indexes
                WHERE indexes."unique" = 1 AND indexes.origin = 'u'
                  AND (SELECT group_concat(name, ',') FROM pragma_index_info(indexes.name)) = 'idempotency_key';
                """;
            if (Convert.ToInt64(
                    await unique.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture) != 1)
            {
                throw new InvalidDataException("Transient runtime operation idempotency constraint is malformed.");
            }
        }
        await VerifyIndexAsync(
            connection,
            "ix_transient_runtime_operations_target",
            "raw_capture_row_id,operation_id",
            cancellationToken).ConfigureAwait(false);
        using var indexDefinition = connection.CreateCommand();
        indexDefinition.CommandText = """
            SELECT COUNT(*) FROM pragma_index_list('transient_runtime_operations')
            WHERE name = 'ix_transient_runtime_operations_target' AND "unique" = 0 AND partial = 0;
            """;
        if (Convert.ToInt64(
                await indexDefinition.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture) != 1)
        {
            throw new InvalidDataException("Transient runtime operation index definition is malformed.");
        }
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Only internal constant schema and PRAGMA statements are passed to this helper.")]
    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static readonly IReadOnlyList<CaptureLaneDefinition> DefaultLaneDefinitions =
    [
        new CaptureLaneDefinition(
            "standard",
            Enabled: true,
            Required: true,
            Ordered: true,
            PolicySha256: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes("v1\nstandard\nTrue\nTrue\nTrue"))))
    ];

    private const string RawCaptureColumns =
        "raw_capture_row_id,capture_id,raw_artifact_id,agent_id,capture_sequence,descriptor_sha256,manifest_sha256,payload_sha256,payload_length,payload_relative_path,sidecar_relative_path,manifest_json,exposure_started_unix_ms,durable_ingress_unix_ms,committed_unix_ms,state,retention_hold,failure_reason,evidence_origin";
    private const string StageEventColumns =
        "raw_capture_row_id,stage_key,candidate_id,state,source,event_unix_ms";
    private const string LaneDefinitionColumns =
        "lane_name,enabled,required,ordered,policy_sha256,pressure_state,created_unix_ms,updated_unix_ms";
    private const string LaneContextColumns =
        "raw_capture_row_id,context_json,context_sha256,context_source";
    private const string LaneWorkColumns =
        "work_id,raw_capture_row_id,lane_name,agent_id,capture_sequence,required,ordered,state,attempt_count,available_unix_ms,lease_token,lease_owner,lease_expires_unix_ms,completion_token,completed_unix_ms,failure_reason,created_unix_ms,updated_unix_ms";
    private const string TransientEventIdentityColumns =
        "event_id,agent_id,created_unix_ms";
    private const string TransientCandidateColumns =
        "candidate_id,event_id,agent_id,mode,required,reservation_identity_sha256,state,phase,candidate_payload,candidate_payload_sha256,finalization_payload,finalization_receipt_identity_sha256,submission_payload,submission_identity_sha256,acknowledgement_payload,acknowledgement_payload_sha256,source_hold_released,quarantine_reason,timeout_unix_ms,created_unix_ms,updated_unix_ms,candidate_state,first_observed_utc_ticks,last_observed_utc_ticks";
    private const string TransientCandidateSourceColumns =
        "candidate_id,source_ordinal,evidence_id,raw_capture_row_id,source_schema,locator_schema,locator_kind,artifact_id,artifact_role,artifact_variant,recipe_identity_sha256,checksum_sha256,observation_started_utc_ticks,observation_ended_utc_ticks,timing_quality,timing_source,timing_version";
    private const string TransientRuntimePolicyColumns =
        "policy_key,mode,required,candidate_timeout_minutes,updated_unix_ms";
    private const string TransientCaptureWorkColumns =
        "raw_capture_row_id,lane_work_id,mode,required,state,artifact_id,manifest_sha256,created_unix_ms,updated_unix_ms";
    private const string TransientCandidateConflictColumns =
        "conflict_id,candidate_id,event_id,reason,observed_unix_ms";
    private const string TransientRuntimeOperationColumns =
        "operation_id,idempotency_key,raw_capture_row_id,lane_work_id,outer_lane_work_id,agent_id,capture_sequence,capture_id,artifact_id,manifest_sha256,payload_sha256,processing_profile_sha256,mode,required,expected_outer_lane_state,expected_work_state,expected_frame_state,expected_failure_reason,expected_outer_lane_updated_unix_ms,expected_work_updated_unix_ms,expected_frame_updated_unix_ms,deployment_run_id,inventory_sha256,legacy_ownership_externally_established,action,actor,reason_code,result_state,completed_unix_ms,receipt_identity_sha256";
    private const string CaptureControlStateColumns =
        "state_key,state,version,updated_unix_ms";
    private const string CaptureControlCommandColumns =
        "idempotency_key,target_state,expected_version,actor,reason,payload_sha256,status,result_state,result_version,changed,requested_unix_ms,completed_unix_ms";
    private const string CaptureScheduleRevisionColumns =
        "revision_id,revision_number,profile_json,profile_sha256,schedule_sha256,source,actor,reason,created_unix_ms";
    private const string CaptureScheduleStateColumns =
        "state_key,active_revision_id,pending_revision_id,version,last_evaluated_unix_ms,last_decision_unix_ms,last_decision_admitted,last_decision_reason,last_decision_profile_id,last_decision_interval_id,next_transition_unix_ms,updated_unix_ms";
    private const string CaptureScheduleActivationColumns =
        "activation_id,idempotency_key,from_revision_id,to_revision_id,actor,reason,state_version,activated_unix_ms";
    private const string CaptureScheduleOverrideColumns =
        "override_id,schedule_revision_id,mode,start_unix_ms,end_unix_ms,setpoint_profile_id,one_shot,consumed_unix_ms,cleared_unix_ms,actor,reason,created_unix_ms";
    private const string CaptureScheduleCommandColumns =
        "idempotency_key,command_kind,payload_sha256,result_active_revision_id,result_pending_revision_id,result_state_version,result_last_evaluated_unix_ms,created_unix_ms,completed_unix_ms";
    private const string CaptureScheduleExpansionColumns =
        "expansion_key,expansion_sha256,revision_id,deployment_location_id,deployment_location_version,preview_start_unix_ms,preview_end_unix_ms,expansion_algorithm_version,time_zone_rule_sha256,solar_algorithm_version,created_unix_ms";
    private const string CaptureScheduleIntervalColumns =
        "expansion_key,ordinal,interval_id,source,disposition,start_unix_ms,end_unix_ms,local_date,setpoint_profile_id,solar_algorithm_version";
    private const string CaptureScheduleUnavailableColumns =
        "expansion_key,ordinal,window_id,source,local_date,start_unix_ms,end_unix_ms,reason_code,solar_algorithm_version";
    private const string CaptureScheduleAdmissionColumns =
        "admission_id,revision_id,override_id,decision_unix_ms,created_unix_ms";
    private const string CaptureScheduleOverrideEventColumns =
        "event_id,override_id,event_kind,actor,reason,occurred_unix_ms";
    private const string CalibrationLibraryBundleColumns =
        "bundle_id,bundle_identity_sha256,source,bundle_json,profile_relative_path,profile_identity_sha256,acquisition_model_identity_sha256,agent_id,rig_id,rig_profile_sha256,sensor_profile_sha256,input_layout_sha256,output_layout_sha256,minimum_gain,maximum_gain,minimum_offset,maximum_offset,minimum_light_exposure_ticks,maximum_light_exposure_ticks,minimum_temperature_c,maximum_temperature_c,effective_from_unix_ms,effective_until_unix_ms,publication_state,retention_hold,failure_reason,created_unix_ms,updated_unix_ms";
    private const string CalibrationLibraryArtifactColumns =
        "bundle_id,ordinal,artifact_id,reference_kind,role,source_index,manifest_relative_path,manifest_sha256,payload_relative_path,payload_sha256,ordered_source_artifact_ids_json,master_recipe_json";
    private const string CalibrationLibraryStateColumns =
        "state_key,active_bundle_id,version,last_selection_reason,last_selection_unix_ms,last_reconciliation_reason,last_reconciliation_unix_ms,updated_unix_ms";
    private const string CalibrationLibraryActivationColumns =
        "activation_id,idempotency_key,from_bundle_id,to_bundle_id,actor,reason,state_version,activated_unix_ms";
    private const string CalibrationLibraryCommandColumns =
        "idempotency_key,command_kind,payload_sha256,result_bundle_id,result_job_id,result_state_version,result_json,created_unix_ms,completed_unix_ms";
    private const string CalibrationAcquisitionJobColumns =
        "job_id,camera_key,idempotency_key,plan_json,plan_sha256,state,phase,attempt_count,bundle_id,failure_reason,actor,reason,created_unix_ms,updated_unix_ms,completed_unix_ms";
    private const string CalibrationLibraryReconciliationColumns =
        "reconciliation_id,evidence_key,source_relative_path,quarantine_relative_path,outcome,reason,operation_state,observed_bytes,observed_unix_ms,completed_unix_ms";

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS raw_capture_sequences (
            agent_id TEXT PRIMARY KEY,
            last_sequence INTEGER NOT NULL CHECK (last_sequence >= 0)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS raw_capture_assignments (
            capture_id TEXT PRIMARY KEY,
            raw_artifact_id TEXT NOT NULL UNIQUE,
            agent_id TEXT NOT NULL,
            capture_sequence INTEGER NOT NULL CHECK (capture_sequence > 0),
            UNIQUE (agent_id, capture_sequence)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS raw_captures (
            raw_capture_row_id INTEGER PRIMARY KEY,
            capture_id TEXT NOT NULL UNIQUE,
            raw_artifact_id TEXT NOT NULL UNIQUE,
            agent_id TEXT NOT NULL,
            capture_sequence INTEGER NOT NULL CHECK (capture_sequence > 0),
            descriptor_sha256 TEXT NOT NULL UNIQUE CHECK (length(descriptor_sha256) = 64),
            manifest_sha256 TEXT NOT NULL CHECK (length(manifest_sha256) = 64),
            payload_sha256 TEXT NOT NULL CHECK (length(payload_sha256) = 64),
            payload_length INTEGER NOT NULL CHECK (payload_length >= 0),
            payload_relative_path TEXT NOT NULL UNIQUE,
            sidecar_relative_path TEXT NOT NULL UNIQUE,
            manifest_json BLOB NOT NULL,
            exposure_started_unix_ms INTEGER NOT NULL,
            durable_ingress_unix_ms INTEGER NOT NULL,
            committed_unix_ms INTEGER NOT NULL,
            state TEXT NOT NULL CHECK (state IN ('committed', 'missing_evidence', 'quarantined')),
            retention_hold INTEGER NOT NULL DEFAULT 1 CHECK (retention_hold IN (0, 1)),
            failure_reason TEXT,
            evidence_origin TEXT NOT NULL DEFAULT 'Unknown' CHECK (evidence_origin IN ('Unknown', 'Simulated', 'DeveloperFixture')),
            UNIQUE (agent_id, capture_sequence),
            FOREIGN KEY (capture_id) REFERENCES raw_capture_assignments(capture_id)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_raw_captures_discovery ON raw_captures(state, agent_id, capture_sequence);
        CREATE INDEX IF NOT EXISTS ix_raw_captures_backlog ON raw_captures(state, durable_ingress_unix_ms);
        CREATE INDEX IF NOT EXISTS ix_raw_captures_retention ON raw_captures(retention_hold, exposure_started_unix_ms);
        CREATE INDEX IF NOT EXISTS ix_raw_captures_gallery_time
            ON raw_captures(exposure_started_unix_ms DESC, capture_sequence DESC, raw_capture_row_id DESC);
        CREATE INDEX IF NOT EXISTS ix_raw_captures_gallery_sequence
            ON raw_captures(capture_sequence DESC, raw_capture_row_id DESC);
        CREATE INDEX IF NOT EXISTS ix_raw_captures_gallery_state
            ON raw_captures(state, capture_sequence DESC, raw_capture_row_id DESC);
        CREATE INDEX IF NOT EXISTS ix_raw_captures_gallery_origin
            ON raw_captures(evidence_origin, capture_sequence DESC, raw_capture_row_id DESC);
        CREATE TABLE IF NOT EXISTS raw_ingress_reconciliation (
            reconciliation_id INTEGER PRIMARY KEY,
            evidence_key TEXT NOT NULL UNIQUE,
            source_relative_path TEXT NOT NULL,
            companion_relative_path TEXT,
            quarantine_relative_path TEXT,
            outcome TEXT NOT NULL CHECK (outcome IN ('cleaned', 'quarantined')),
            reason TEXT NOT NULL,
            operation_state TEXT NOT NULL CHECK (operation_state IN ('planned', 'completed')),
            observed_bytes INTEGER NOT NULL DEFAULT 0,
            observed_unix_ms INTEGER NOT NULL,
            completed_unix_ms INTEGER
        ) STRICT;
        CREATE TABLE IF NOT EXISTS capture_lane_definitions (
            lane_name TEXT PRIMARY KEY,
            enabled INTEGER NOT NULL CHECK (enabled IN (0, 1)),
            required INTEGER NOT NULL CHECK (required IN (0, 1)),
            ordered INTEGER NOT NULL CHECK (ordered IN (0, 1)),
            policy_sha256 TEXT NOT NULL CHECK (length(policy_sha256) = 64),
            pressure_state INTEGER NOT NULL DEFAULT 0 CHECK (pressure_state IN (0, 1, 2)),
            created_unix_ms INTEGER NOT NULL,
            updated_unix_ms INTEGER NOT NULL
        ) STRICT;
        CREATE TABLE IF NOT EXISTS capture_lane_contexts (
            raw_capture_row_id INTEGER PRIMARY KEY,
            context_json BLOB NOT NULL,
            context_sha256 TEXT NOT NULL CHECK (length(context_sha256) = 64),
            context_source TEXT NOT NULL CHECK (context_source IN ('capture', 'manifest-fallback')),
            FOREIGN KEY (raw_capture_row_id) REFERENCES raw_captures(raw_capture_row_id) ON DELETE CASCADE
        ) STRICT;
        CREATE TABLE IF NOT EXISTS capture_lane_work (
            work_id INTEGER PRIMARY KEY,
             raw_capture_row_id INTEGER NOT NULL,
             lane_name TEXT NOT NULL,
             agent_id TEXT NOT NULL,
             capture_sequence INTEGER NOT NULL CHECK (capture_sequence > 0),
            required INTEGER NOT NULL CHECK (required IN (0, 1)),
            ordered INTEGER NOT NULL CHECK (ordered IN (0, 1)),
            state TEXT NOT NULL CHECK (state IN ('pending', 'leased', 'retry_wait', 'completed', 'quarantined', 'abandoned')),
            attempt_count INTEGER NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
            available_unix_ms INTEGER NOT NULL,
            lease_token TEXT,
            lease_owner TEXT,
            lease_expires_unix_ms INTEGER,
            completion_token TEXT,
            completed_unix_ms INTEGER,
            failure_reason TEXT,
            created_unix_ms INTEGER NOT NULL,
            updated_unix_ms INTEGER NOT NULL,
            UNIQUE (raw_capture_row_id, lane_name),
            FOREIGN KEY (raw_capture_row_id) REFERENCES raw_captures(raw_capture_row_id) ON DELETE CASCADE,
            FOREIGN KEY (lane_name) REFERENCES capture_lane_definitions(lane_name)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_capture_lane_work_claim
            ON capture_lane_work(lane_name, state, available_unix_ms, work_id);
        CREATE INDEX IF NOT EXISTS ix_capture_lane_work_lease
            ON capture_lane_work(state, lease_expires_unix_ms);
        CREATE INDEX IF NOT EXISTS ix_capture_lane_work_backlog
            ON capture_lane_work(lane_name, state, created_unix_ms);
        CREATE INDEX IF NOT EXISTS ix_capture_lane_work_raw
            ON capture_lane_work(raw_capture_row_id, required, state);
        CREATE INDEX IF NOT EXISTS ix_capture_lane_work_ordered
            ON capture_lane_work(lane_name, agent_id, capture_sequence)
            WHERE state NOT IN ('completed', 'abandoned');
        CREATE TABLE IF NOT EXISTS capture_control_state (
            state_key INTEGER PRIMARY KEY CHECK (state_key = 1),
            state TEXT NOT NULL CHECK (state IN ('running', 'pause_requested', 'paused')),
            version INTEGER NOT NULL CHECK (version >= 0),
            updated_unix_ms INTEGER NOT NULL
        ) STRICT;
        INSERT INTO capture_control_state(state_key, state, version, updated_unix_ms)
        VALUES (1, 'running', 0, unixepoch('subsec') * 1000)
        ON CONFLICT(state_key) DO NOTHING;
        CREATE TABLE IF NOT EXISTS capture_control_commands (
            idempotency_key TEXT PRIMARY KEY CHECK (length(idempotency_key) BETWEEN 1 AND 128),
            target_state TEXT NOT NULL CHECK (target_state IN ('running', 'paused')),
            expected_version INTEGER CHECK (expected_version IS NULL OR expected_version >= 0),
            actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 128),
            reason TEXT CHECK (reason IS NULL OR length(reason) <= 512),
            payload_sha256 TEXT NOT NULL CHECK (length(payload_sha256) = 64),
            status TEXT NOT NULL CHECK (status IN ('pending', 'completed')),
            result_state TEXT CHECK (result_state IS NULL OR result_state IN ('running', 'paused')),
            result_version INTEGER CHECK (result_version IS NULL OR result_version >= 0),
            changed INTEGER NOT NULL CHECK (changed IN (0, 1)),
            requested_unix_ms INTEGER NOT NULL,
            completed_unix_ms INTEGER
        ) STRICT;
        """;

    private const string StageEventSchemaSql = """
        CREATE TABLE raw_capture_stage_events (
            raw_capture_row_id INTEGER NOT NULL,
            stage_key TEXT NOT NULL CHECK (length(stage_key) BETWEEN 1 AND 128),
            candidate_id TEXT NOT NULL DEFAULT '' CHECK (candidate_id = '' OR length(candidate_id) = 32),
            state TEXT NOT NULL CHECK (length(state) BETWEEN 1 AND 128),
            source TEXT NOT NULL CHECK (length(source) BETWEEN 1 AND 128),
            event_unix_ms INTEGER NOT NULL,
            PRIMARY KEY (raw_capture_row_id, candidate_id, stage_key),
            FOREIGN KEY (raw_capture_row_id) REFERENCES raw_captures(raw_capture_row_id) ON DELETE CASCADE
        ) STRICT;
        """;

    private const string CaptureScheduleSchemaSql = """
        CREATE TABLE IF NOT EXISTS capture_schedule_revisions (
            revision_id TEXT PRIMARY KEY CHECK (length(revision_id) BETWEEN 1 AND 128),
            revision_number INTEGER NOT NULL UNIQUE CHECK (revision_number > 0),
            profile_json BLOB NOT NULL,
            profile_sha256 TEXT NOT NULL CHECK (length(profile_sha256) = 64),
            schedule_sha256 TEXT NOT NULL CHECK (length(schedule_sha256) = 64),
            source TEXT NOT NULL CHECK (length(source) BETWEEN 1 AND 32),
            actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 128),
            reason TEXT CHECK (reason IS NULL OR length(reason) <= 512),
            created_unix_ms INTEGER NOT NULL
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_capture_schedule_revisions_created
            ON capture_schedule_revisions(created_unix_ms, revision_number);
        CREATE TABLE IF NOT EXISTS capture_schedule_state (
            state_key INTEGER PRIMARY KEY CHECK (state_key = 1),
            active_revision_id TEXT NOT NULL,
            pending_revision_id TEXT,
            version INTEGER NOT NULL CHECK (version >= 0),
            last_evaluated_unix_ms INTEGER,
            last_decision_unix_ms INTEGER,
            last_decision_admitted INTEGER CHECK (last_decision_admitted IS NULL OR last_decision_admitted IN (0, 1)),
            last_decision_reason TEXT,
            last_decision_profile_id TEXT,
            last_decision_interval_id TEXT,
            next_transition_unix_ms INTEGER,
            updated_unix_ms INTEGER NOT NULL,
            FOREIGN KEY (active_revision_id) REFERENCES capture_schedule_revisions(revision_id),
            FOREIGN KEY (pending_revision_id) REFERENCES capture_schedule_revisions(revision_id)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS capture_schedule_activations (
            activation_id INTEGER PRIMARY KEY,
            idempotency_key TEXT NOT NULL UNIQUE CHECK (length(idempotency_key) BETWEEN 1 AND 128),
            from_revision_id TEXT,
            to_revision_id TEXT NOT NULL,
            actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 128),
            reason TEXT CHECK (reason IS NULL OR length(reason) <= 512),
            state_version INTEGER NOT NULL CHECK (state_version > 0),
            activated_unix_ms INTEGER NOT NULL,
            FOREIGN KEY (from_revision_id) REFERENCES capture_schedule_revisions(revision_id),
            FOREIGN KEY (to_revision_id) REFERENCES capture_schedule_revisions(revision_id)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS capture_schedule_overrides (
            override_id TEXT PRIMARY KEY CHECK (length(override_id) BETWEEN 1 AND 128),
            schedule_revision_id TEXT NOT NULL,
            mode TEXT NOT NULL CHECK (mode IN ('force_closed', 'force_open')),
            start_unix_ms INTEGER NOT NULL,
            end_unix_ms INTEGER NOT NULL CHECK (end_unix_ms > start_unix_ms),
            setpoint_profile_id TEXT,
            one_shot INTEGER NOT NULL CHECK (one_shot IN (0, 1)),
            consumed_unix_ms INTEGER,
            cleared_unix_ms INTEGER,
            actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 128),
            reason TEXT CHECK (reason IS NULL OR length(reason) <= 512),
            created_unix_ms INTEGER NOT NULL,
            CHECK ((mode = 'force_open' AND setpoint_profile_id IS NOT NULL) OR
                   (mode = 'force_closed' AND setpoint_profile_id IS NULL)),
            CHECK (one_shot = 0 OR mode = 'force_open'),
            FOREIGN KEY (schedule_revision_id) REFERENCES capture_schedule_revisions(revision_id)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_capture_schedule_overrides_active
            ON capture_schedule_overrides(cleared_unix_ms, end_unix_ms, mode, override_id);
        CREATE TABLE IF NOT EXISTS capture_schedule_commands (
            idempotency_key TEXT PRIMARY KEY CHECK (length(idempotency_key) BETWEEN 1 AND 128),
            command_kind TEXT NOT NULL CHECK (length(command_kind) BETWEEN 1 AND 32),
            payload_sha256 TEXT NOT NULL CHECK (length(payload_sha256) = 64),
            result_active_revision_id TEXT NOT NULL,
            result_pending_revision_id TEXT,
            result_state_version INTEGER CHECK (result_state_version IS NULL OR result_state_version >= 0),
            result_last_evaluated_unix_ms INTEGER,
            created_unix_ms INTEGER NOT NULL,
            completed_unix_ms INTEGER,
            FOREIGN KEY (result_active_revision_id) REFERENCES capture_schedule_revisions(revision_id),
            FOREIGN KEY (result_pending_revision_id) REFERENCES capture_schedule_revisions(revision_id)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS capture_schedule_expansions (
            expansion_key TEXT PRIMARY KEY CHECK (length(expansion_key) = 64),
            expansion_sha256 TEXT NOT NULL CHECK (length(expansion_sha256) = 64),
            revision_id TEXT NOT NULL,
            deployment_location_id TEXT NOT NULL CHECK (length(deployment_location_id) BETWEEN 1 AND 128),
            deployment_location_version INTEGER NOT NULL CHECK (deployment_location_version > 0),
            preview_start_unix_ms INTEGER NOT NULL,
            preview_end_unix_ms INTEGER NOT NULL CHECK (preview_end_unix_ms > preview_start_unix_ms),
            expansion_algorithm_version TEXT NOT NULL,
            time_zone_rule_sha256 TEXT NOT NULL CHECK (length(time_zone_rule_sha256) = 64),
            solar_algorithm_version TEXT NOT NULL,
            created_unix_ms INTEGER NOT NULL,
            FOREIGN KEY (revision_id) REFERENCES capture_schedule_revisions(revision_id)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_capture_schedule_expansions_lookup
            ON capture_schedule_expansions(
                revision_id, deployment_location_id, deployment_location_version,
                preview_start_unix_ms, preview_end_unix_ms);
        CREATE TABLE IF NOT EXISTS capture_schedule_intervals (
            expansion_key TEXT NOT NULL,
            ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
            interval_id TEXT NOT NULL,
            source TEXT NOT NULL,
            disposition TEXT NOT NULL CHECK (disposition IN ('open', 'closed')),
            start_unix_ms INTEGER NOT NULL,
            end_unix_ms INTEGER NOT NULL CHECK (end_unix_ms > start_unix_ms),
            local_date TEXT,
            setpoint_profile_id TEXT,
            solar_algorithm_version TEXT,
            PRIMARY KEY (expansion_key, ordinal),
            FOREIGN KEY (expansion_key) REFERENCES capture_schedule_expansions(expansion_key) ON DELETE CASCADE
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_capture_schedule_intervals_bounds
            ON capture_schedule_intervals(expansion_key, start_unix_ms, end_unix_ms, ordinal);
        CREATE TABLE IF NOT EXISTS capture_schedule_unavailable (
            expansion_key TEXT NOT NULL,
            ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
            window_id TEXT NOT NULL,
            source TEXT NOT NULL,
            local_date TEXT NOT NULL,
            start_unix_ms INTEGER NOT NULL,
            end_unix_ms INTEGER NOT NULL CHECK (end_unix_ms > start_unix_ms),
            reason_code TEXT NOT NULL,
            solar_algorithm_version TEXT NOT NULL,
            PRIMARY KEY (expansion_key, ordinal),
            FOREIGN KEY (expansion_key) REFERENCES capture_schedule_expansions(expansion_key) ON DELETE CASCADE
        ) STRICT;
        CREATE TABLE IF NOT EXISTS capture_schedule_admissions (
            admission_id TEXT PRIMARY KEY CHECK (length(admission_id) BETWEEN 1 AND 128),
            revision_id TEXT NOT NULL,
            override_id TEXT,
            decision_unix_ms INTEGER NOT NULL,
            created_unix_ms INTEGER NOT NULL,
            FOREIGN KEY (revision_id) REFERENCES capture_schedule_revisions(revision_id),
            FOREIGN KEY (override_id) REFERENCES capture_schedule_overrides(override_id)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS capture_schedule_override_events (
            event_id TEXT PRIMARY KEY CHECK (length(event_id) BETWEEN 1 AND 128),
            override_id TEXT NOT NULL,
            event_kind TEXT NOT NULL CHECK (event_kind IN ('created', 'consumed', 'cleared')),
            actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 128),
            reason TEXT CHECK (reason IS NULL OR length(reason) <= 512),
            occurred_unix_ms INTEGER NOT NULL,
            FOREIGN KEY (override_id) REFERENCES capture_schedule_overrides(override_id)
        ) STRICT;
        """;

    private const string NamedProfileSchemaSql = """
        CREATE TABLE named_rig_profiles (
            profile_id TEXT PRIMARY KEY CHECK (length(profile_id) BETWEEN 1 AND 128),
            display_name TEXT COLLATE NOCASE NOT NULL UNIQUE CHECK (length(display_name) BETWEEN 1 AND 128),
            created_unix_ms INTEGER NOT NULL,
            updated_unix_ms INTEGER NOT NULL
        ) STRICT;
        CREATE TABLE named_equipment_definitions (
            definition_id TEXT PRIMARY KEY CHECK (length(definition_id) BETWEEN 1 AND 128),
            kind TEXT NOT NULL CHECK (kind IN ('camera', 'optics', 'mount')),
            display_name TEXT COLLATE NOCASE NOT NULL CHECK (length(display_name) BETWEEN 1 AND 128),
            created_unix_ms INTEGER NOT NULL,
            updated_unix_ms INTEGER NOT NULL,
            UNIQUE (kind, display_name),
            UNIQUE (definition_id, kind)
        ) STRICT;
        CREATE TABLE named_equipment_revisions (
            revision_id TEXT PRIMARY KEY CHECK (length(revision_id) BETWEEN 1 AND 128),
            definition_id TEXT NOT NULL,
            revision_number INTEGER NOT NULL CHECK (revision_number > 0),
            definition_json BLOB NOT NULL CHECK (length(definition_json) BETWEEN 1 AND 1048576),
            definition_sha256 TEXT NOT NULL CHECK (length(definition_sha256) = 64),
            created_unix_ms INTEGER NOT NULL,
            UNIQUE (definition_id, revision_number),
            FOREIGN KEY (definition_id) REFERENCES named_equipment_definitions(definition_id)
        ) STRICT;
        CREATE TRIGGER tr_named_equipment_revisions_immutable
        BEFORE UPDATE ON named_equipment_revisions
        BEGIN SELECT RAISE(ABORT, 'equipment revisions are immutable'); END;
        CREATE TRIGGER tr_named_equipment_revisions_no_delete
        BEFORE DELETE ON named_equipment_revisions
        BEGIN SELECT RAISE(ABORT, 'equipment revisions are immutable'); END;
        CREATE TABLE named_rig_revisions (
            revision_id TEXT PRIMARY KEY CHECK (length(revision_id) BETWEEN 1 AND 128),
            profile_id TEXT NOT NULL,
            revision_number INTEGER NOT NULL CHECK (revision_number > 0),
            camera_revision_id TEXT NOT NULL,
            optics_revision_id TEXT NOT NULL,
            mount_revision_id TEXT NOT NULL,
            rig_json BLOB NOT NULL CHECK (length(rig_json) BETWEEN 1 AND 1048576),
            rig_sha256 TEXT NOT NULL CHECK (length(rig_sha256) = 64),
            source_schedule_revision_id TEXT,
            created_unix_ms INTEGER NOT NULL,
            UNIQUE (profile_id, revision_number),
            FOREIGN KEY (profile_id) REFERENCES named_rig_profiles(profile_id),
            FOREIGN KEY (camera_revision_id) REFERENCES named_equipment_revisions(revision_id),
            FOREIGN KEY (optics_revision_id) REFERENCES named_equipment_revisions(revision_id),
            FOREIGN KEY (mount_revision_id) REFERENCES named_equipment_revisions(revision_id),
            FOREIGN KEY (source_schedule_revision_id) REFERENCES capture_schedule_revisions(revision_id)
        ) STRICT;
        CREATE TRIGGER tr_named_rig_revisions_immutable
        BEFORE UPDATE ON named_rig_revisions
        BEGIN SELECT RAISE(ABORT, 'rig revisions are immutable'); END;
        CREATE TRIGGER tr_named_rig_revisions_no_delete
        BEFORE DELETE ON named_rig_revisions
        BEGIN SELECT RAISE(ABORT, 'rig revisions are immutable'); END;
        CREATE TABLE named_rig_selection (
            state_key INTEGER PRIMARY KEY CHECK (state_key = 1),
            active_revision_id TEXT,
            pending_revision_id TEXT,
            pending_command_key TEXT CHECK (pending_command_key IS NULL OR length(pending_command_key) BETWEEN 1 AND 128),
            pending_schedule_revision_id TEXT,
            pending_schedule_version INTEGER CHECK (pending_schedule_version >= 0),
            version INTEGER NOT NULL CHECK (version >= 0),
            updated_unix_ms INTEGER NOT NULL,
            CHECK ((pending_revision_id IS NULL AND pending_command_key IS NULL AND pending_schedule_revision_id IS NULL AND pending_schedule_version IS NULL)
                OR (pending_revision_id IS NOT NULL AND pending_command_key IS NOT NULL AND pending_schedule_revision_id IS NOT NULL AND pending_schedule_version IS NOT NULL)),
            FOREIGN KEY (active_revision_id) REFERENCES named_rig_revisions(revision_id),
            FOREIGN KEY (pending_revision_id) REFERENCES named_rig_revisions(revision_id),
            FOREIGN KEY (pending_schedule_revision_id) REFERENCES capture_schedule_revisions(revision_id)
        ) STRICT;
        INSERT INTO named_rig_selection(state_key, active_revision_id, pending_revision_id, version, updated_unix_ms)
        VALUES (1, NULL, NULL, 0, unixepoch('subsec') * 1000);
        CREATE TABLE named_rig_selection_commands (
            idempotency_key TEXT PRIMARY KEY CHECK (length(idempotency_key) BETWEEN 1 AND 128),
            command_kind TEXT NOT NULL CHECK (command_kind IN ('stage', 'activate', 'cancel', 'rollback')),
            expected_version INTEGER NOT NULL CHECK (expected_version >= 0),
            target_revision_id TEXT,
            actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 128),
            request_sha256 TEXT NOT NULL CHECK (length(request_sha256) = 64),
            acknowledged_unvalidated INTEGER NOT NULL CHECK (acknowledged_unvalidated IN (0, 1)),
            result_json BLOB NOT NULL CHECK (length(result_json) BETWEEN 1 AND 1048576),
            created_unix_ms INTEGER NOT NULL,
            completed_unix_ms INTEGER,
            FOREIGN KEY (target_revision_id) REFERENCES named_rig_revisions(revision_id)
        ) STRICT;
        CREATE TABLE named_rig_selection_receipts (
            receipt_id TEXT PRIMARY KEY CHECK (length(receipt_id) BETWEEN 1 AND 128),
            idempotency_key TEXT NOT NULL UNIQUE,
            from_revision_id TEXT,
            to_revision_id TEXT,
            disposition TEXT NOT NULL CHECK (disposition IN ('staged', 'active', 'restart_required', 'cancelled', 'rolled_back')),
            state_version INTEGER NOT NULL CHECK (state_version > 0),
            created_unix_ms INTEGER NOT NULL,
            stage_command_key TEXT,
            FOREIGN KEY (idempotency_key) REFERENCES named_rig_selection_commands(idempotency_key),
            FOREIGN KEY (stage_command_key) REFERENCES named_rig_selection_commands(idempotency_key),
            FOREIGN KEY (from_revision_id) REFERENCES named_rig_revisions(revision_id),
            FOREIGN KEY (to_revision_id) REFERENCES named_rig_revisions(revision_id)
        ) STRICT;
        """;

    private const string CalibrationLibrarySchemaSql = """
        CREATE TABLE IF NOT EXISTS calibration_library_bundles (
            bundle_id TEXT PRIMARY KEY CHECK (length(bundle_id) BETWEEN 1 AND 128),
            bundle_identity_sha256 TEXT NOT NULL UNIQUE CHECK (length(bundle_identity_sha256) = 64),
            source TEXT NOT NULL CHECK (source IN ('synthetic-references-v1', 'virtual-acquisition-v1')),
            bundle_json BLOB NOT NULL CHECK (length(bundle_json) BETWEEN 1 AND 1048576),
            profile_relative_path TEXT COLLATE NOCASE NOT NULL UNIQUE,
            profile_identity_sha256 TEXT NOT NULL CHECK (length(profile_identity_sha256) = 64),
            acquisition_model_identity_sha256 TEXT NOT NULL CHECK (length(acquisition_model_identity_sha256) = 64),
            agent_id TEXT NOT NULL CHECK (length(agent_id) BETWEEN 1 AND 128),
            rig_id TEXT NOT NULL CHECK (length(rig_id) BETWEEN 1 AND 128),
            rig_profile_sha256 TEXT NOT NULL CHECK (length(rig_profile_sha256) = 64),
            sensor_profile_sha256 TEXT NOT NULL CHECK (length(sensor_profile_sha256) = 64),
            input_layout_sha256 TEXT NOT NULL CHECK (length(input_layout_sha256) = 64),
            output_layout_sha256 TEXT NOT NULL CHECK (length(output_layout_sha256) = 64),
            minimum_gain REAL NOT NULL,
            maximum_gain REAL NOT NULL CHECK (maximum_gain >= minimum_gain),
            minimum_offset REAL,
            maximum_offset REAL,
            minimum_light_exposure_ticks INTEGER,
            maximum_light_exposure_ticks INTEGER,
            minimum_temperature_c REAL,
            maximum_temperature_c REAL,
            effective_from_unix_ms INTEGER NOT NULL,
            effective_until_unix_ms INTEGER,
            publication_state TEXT NOT NULL CHECK (publication_state IN ('published', 'incomplete', 'corrupt', 'quarantined')),
            retention_hold INTEGER NOT NULL DEFAULT 1 CHECK (retention_hold IN (0, 1)),
            failure_reason TEXT,
            created_unix_ms INTEGER NOT NULL,
            updated_unix_ms INTEGER NOT NULL,
            CHECK ((minimum_offset IS NULL AND maximum_offset IS NULL) OR
                   (minimum_offset IS NOT NULL AND maximum_offset IS NOT NULL AND maximum_offset >= minimum_offset)),
            CHECK ((minimum_light_exposure_ticks IS NULL AND maximum_light_exposure_ticks IS NULL) OR
                   (minimum_light_exposure_ticks > 0 AND maximum_light_exposure_ticks >= minimum_light_exposure_ticks)),
            CHECK ((minimum_temperature_c IS NULL AND maximum_temperature_c IS NULL) OR
                   (minimum_temperature_c IS NOT NULL AND maximum_temperature_c IS NOT NULL AND maximum_temperature_c >= minimum_temperature_c)),
            CHECK (effective_until_unix_ms IS NULL OR effective_until_unix_ms > effective_from_unix_ms)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_calibration_library_bundles_selection
            ON calibration_library_bundles(
                publication_state, agent_id, rig_id, rig_profile_sha256, sensor_profile_sha256,
                effective_from_unix_ms, effective_until_unix_ms, bundle_id);
        CREATE INDEX IF NOT EXISTS ix_calibration_library_bundles_created
            ON calibration_library_bundles(created_unix_ms DESC, bundle_id);
        CREATE TABLE IF NOT EXISTS calibration_library_artifacts (
            bundle_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
            artifact_id TEXT NOT NULL UNIQUE,
            reference_kind TEXT NOT NULL CHECK (reference_kind IN ('bias', 'dark', 'flat', 'defect')),
            role TEXT NOT NULL CHECK (role IN ('source', 'master')),
            source_index INTEGER CHECK (source_index IS NULL OR source_index BETWEEN 0 AND 2),
            manifest_relative_path TEXT COLLATE NOCASE NOT NULL UNIQUE,
            manifest_sha256 TEXT NOT NULL CHECK (length(manifest_sha256) = 64),
            payload_relative_path TEXT COLLATE NOCASE NOT NULL UNIQUE,
            payload_sha256 TEXT NOT NULL CHECK (length(payload_sha256) = 64),
            ordered_source_artifact_ids_json BLOB NOT NULL,
            master_recipe_json BLOB,
            PRIMARY KEY (bundle_id, ordinal),
            CHECK ((role = 'source' AND source_index IS NOT NULL AND master_recipe_json IS NULL) OR
                   (role = 'master' AND source_index IS NULL)),
            FOREIGN KEY (bundle_id) REFERENCES calibration_library_bundles(bundle_id) ON DELETE CASCADE
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_calibration_library_artifacts_role
            ON calibration_library_artifacts(bundle_id, role, reference_kind, source_index, ordinal);
        CREATE TABLE IF NOT EXISTS calibration_library_state (
            state_key INTEGER PRIMARY KEY CHECK (state_key = 1),
            active_bundle_id TEXT,
            version INTEGER NOT NULL CHECK (version >= 0),
            last_selection_reason TEXT,
            last_selection_unix_ms INTEGER,
            last_reconciliation_reason TEXT,
            last_reconciliation_unix_ms INTEGER,
            updated_unix_ms INTEGER NOT NULL,
            FOREIGN KEY (active_bundle_id) REFERENCES calibration_library_bundles(bundle_id)
        ) STRICT;
        INSERT INTO calibration_library_state(state_key, active_bundle_id, version, updated_unix_ms)
        VALUES (1, NULL, 0, unixepoch('subsec') * 1000)
        ON CONFLICT(state_key) DO NOTHING;
        CREATE TABLE IF NOT EXISTS calibration_library_activations (
            activation_id INTEGER PRIMARY KEY,
            idempotency_key TEXT NOT NULL UNIQUE CHECK (length(idempotency_key) BETWEEN 1 AND 128),
            from_bundle_id TEXT,
            to_bundle_id TEXT NOT NULL,
            actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 128),
            reason TEXT CHECK (reason IS NULL OR length(reason) <= 512),
            state_version INTEGER NOT NULL CHECK (state_version > 0),
            activated_unix_ms INTEGER NOT NULL,
            FOREIGN KEY (from_bundle_id) REFERENCES calibration_library_bundles(bundle_id),
            FOREIGN KEY (to_bundle_id) REFERENCES calibration_library_bundles(bundle_id)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_calibration_library_activations_history
            ON calibration_library_activations(activated_unix_ms DESC, activation_id DESC);
        CREATE TABLE IF NOT EXISTS calibration_library_commands (
            idempotency_key TEXT PRIMARY KEY CHECK (length(idempotency_key) BETWEEN 1 AND 128),
            command_kind TEXT NOT NULL CHECK (command_kind IN ('acquire', 'cancel', 'activate', 'rollback')),
            payload_sha256 TEXT NOT NULL CHECK (length(payload_sha256) = 64),
            result_bundle_id TEXT,
            result_job_id TEXT,
            result_state_version INTEGER CHECK (result_state_version IS NULL OR result_state_version >= 0),
            result_json BLOB NOT NULL CHECK (length(result_json) BETWEEN 1 AND 1048576),
            created_unix_ms INTEGER NOT NULL,
            completed_unix_ms INTEGER,
            FOREIGN KEY (result_bundle_id) REFERENCES calibration_library_bundles(bundle_id),
            FOREIGN KEY (result_job_id) REFERENCES calibration_acquisition_jobs(job_id)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS calibration_acquisition_jobs (
            job_id TEXT PRIMARY KEY CHECK (length(job_id) BETWEEN 1 AND 128),
            camera_key TEXT NOT NULL CHECK (length(camera_key) BETWEEN 1 AND 256),
            idempotency_key TEXT NOT NULL UNIQUE CHECK (length(idempotency_key) BETWEEN 1 AND 128),
            plan_json BLOB NOT NULL CHECK (length(plan_json) BETWEEN 1 AND 1048576),
            plan_sha256 TEXT NOT NULL CHECK (length(plan_sha256) = 64),
            state TEXT NOT NULL CHECK (state IN ('planned', 'acquiring', 'building', 'publishing', 'published', 'failed', 'cancelled')),
            phase TEXT NOT NULL CHECK (length(phase) BETWEEN 1 AND 64),
            attempt_count INTEGER NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
            bundle_id TEXT,
            failure_reason TEXT,
            actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 128),
            reason TEXT CHECK (reason IS NULL OR length(reason) <= 512),
            created_unix_ms INTEGER NOT NULL,
            updated_unix_ms INTEGER NOT NULL,
            completed_unix_ms INTEGER,
            FOREIGN KEY (bundle_id) REFERENCES calibration_library_bundles(bundle_id)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_calibration_acquisition_jobs_camera
            ON calibration_acquisition_jobs(camera_key, state, created_unix_ms, job_id);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_calibration_acquisition_jobs_camera_nonterminal
            ON calibration_acquisition_jobs(camera_key)
            WHERE state NOT IN ('published', 'failed', 'cancelled');
        CREATE TABLE IF NOT EXISTS calibration_library_reconciliation (
            reconciliation_id INTEGER PRIMARY KEY,
            evidence_key TEXT NOT NULL UNIQUE CHECK (length(evidence_key) = 64),
            source_relative_path TEXT NOT NULL,
            quarantine_relative_path TEXT,
            outcome TEXT NOT NULL CHECK (outcome IN ('adopted', 'failed', 'quarantined')),
            reason TEXT NOT NULL,
            operation_state TEXT NOT NULL CHECK (operation_state IN ('planned', 'completed')),
            observed_bytes INTEGER NOT NULL DEFAULT 0 CHECK (observed_bytes >= 0),
            observed_unix_ms INTEGER NOT NULL,
            completed_unix_ms INTEGER
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_calibration_library_reconciliation_state
            ON calibration_library_reconciliation(operation_state, observed_unix_ms, reconciliation_id);
        """;

    private const string TransientRuntimeOperationsSchemaSql = """
        CREATE TABLE IF NOT EXISTS transient_runtime_operations (
            operation_id INTEGER PRIMARY KEY,
            idempotency_key TEXT NOT NULL UNIQUE CHECK (length(idempotency_key) BETWEEN 1 AND 128),
            raw_capture_row_id INTEGER NOT NULL,
            lane_work_id INTEGER NOT NULL,
            outer_lane_work_id INTEGER NOT NULL,
            agent_id TEXT NOT NULL CHECK (length(agent_id) BETWEEN 1 AND 128),
            capture_sequence INTEGER NOT NULL CHECK (capture_sequence > 0),
            capture_id TEXT NOT NULL CHECK (length(capture_id) = 32),
            artifact_id TEXT NOT NULL CHECK (length(artifact_id) = 32),
            manifest_sha256 TEXT NOT NULL CHECK (length(manifest_sha256) = 64),
            payload_sha256 TEXT NOT NULL CHECK (length(payload_sha256) = 64),
            processing_profile_sha256 TEXT NOT NULL CHECK (length(processing_profile_sha256) = 64),
            mode TEXT NOT NULL CHECK (mode IN ('edge', 'hybrid')),
            required INTEGER NOT NULL CHECK (required IN (0, 1)),
            expected_outer_lane_state TEXT NOT NULL CHECK (expected_outer_lane_state = 'completed'),
            expected_work_state TEXT NOT NULL CHECK (expected_work_state = 'quarantined'),
            expected_frame_state TEXT NOT NULL CHECK (expected_frame_state = 'quarantined'),
            expected_failure_reason TEXT NOT NULL CHECK (length(expected_failure_reason) BETWEEN 1 AND 128),
            expected_outer_lane_updated_unix_ms INTEGER NOT NULL,
            expected_work_updated_unix_ms INTEGER NOT NULL,
            expected_frame_updated_unix_ms INTEGER NOT NULL,
            deployment_run_id TEXT NOT NULL CHECK (length(deployment_run_id) BETWEEN 1 AND 128),
            inventory_sha256 TEXT NOT NULL CHECK (
                length(inventory_sha256) = 64 AND inventory_sha256 NOT GLOB '*[^0-9A-F]*'),
            legacy_ownership_externally_established INTEGER NOT NULL
                CHECK (legacy_ownership_externally_established = 1),
            action TEXT NOT NULL CHECK (action = 'abandon'),
            actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 128),
            reason_code TEXT NOT NULL CHECK (length(reason_code) BETWEEN 1 AND 64),
            result_state TEXT NOT NULL CHECK (result_state = 'abandoned'),
            completed_unix_ms INTEGER NOT NULL,
            receipt_identity_sha256 TEXT NOT NULL CHECK (
                length(receipt_identity_sha256) = 64 AND receipt_identity_sha256 NOT GLOB '*[^0-9A-F]*'),
            FOREIGN KEY (raw_capture_row_id) REFERENCES raw_captures(raw_capture_row_id),
            FOREIGN KEY (lane_work_id) REFERENCES transient_capture_work(lane_work_id),
            FOREIGN KEY (outer_lane_work_id) REFERENCES capture_lane_work(work_id)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_transient_runtime_operations_target
            ON transient_runtime_operations(raw_capture_row_id, operation_id DESC);
        """;

    private static readonly string TransientSchemaSql = """
        CREATE TABLE IF NOT EXISTS transient_runtime_policy (
            policy_key INTEGER PRIMARY KEY CHECK (policy_key = 1),
            mode TEXT NOT NULL CHECK (mode IN ('off', 'edge', 'central', 'hybrid')),
            required INTEGER NOT NULL CHECK (required IN (0, 1)),
            candidate_timeout_minutes INTEGER NOT NULL CHECK (candidate_timeout_minutes > 0),
            updated_unix_ms INTEGER NOT NULL
        ) STRICT;
        CREATE TABLE IF NOT EXISTS transient_event_identities (
            event_id TEXT PRIMARY KEY,
            agent_id TEXT NOT NULL,
            created_unix_ms INTEGER NOT NULL
        ) STRICT;
        CREATE TABLE IF NOT EXISTS transient_candidates (
            candidate_id TEXT PRIMARY KEY,
            event_id TEXT NOT NULL,
            agent_id TEXT NOT NULL,
            mode TEXT NOT NULL CHECK (mode IN ('edge', 'hybrid')),
            required INTEGER NOT NULL CHECK (required IN (0, 1)),
            reservation_identity_sha256 TEXT NOT NULL CHECK (length(reservation_identity_sha256) = 64),
            state TEXT NOT NULL CHECK (state IN ('pending', 'provisional', 'validated', 'rejected', 'needs_review')),
            phase TEXT NOT NULL CHECK (phase IN ('reserved', 'candidate_persisted', 'finalized', 'handoff_pending', 'acknowledged', 'quarantined')),
            candidate_payload BLOB,
            candidate_payload_sha256 TEXT CHECK (candidate_payload_sha256 IS NULL OR length(candidate_payload_sha256) = 64),
            finalization_payload BLOB,
            finalization_receipt_identity_sha256 TEXT CHECK (finalization_receipt_identity_sha256 IS NULL OR length(finalization_receipt_identity_sha256) = 64),
            submission_payload BLOB,
            submission_identity_sha256 TEXT CHECK (submission_identity_sha256 IS NULL OR length(submission_identity_sha256) = 64),
            acknowledgement_payload BLOB,
            acknowledgement_payload_sha256 TEXT CHECK (acknowledgement_payload_sha256 IS NULL OR length(acknowledgement_payload_sha256) = 64),
            source_hold_released INTEGER NOT NULL DEFAULT 0 CHECK (source_hold_released IN (0, 1)),
            quarantine_reason TEXT,
            timeout_unix_ms INTEGER NOT NULL,
            created_unix_ms INTEGER NOT NULL,
            updated_unix_ms INTEGER NOT NULL,
            candidate_state TEXT CHECK (candidate_state IS NULL OR candidate_state IN ('PendingContext', 'Provisional', 'Complete', 'Rejected')),
            first_observed_utc_ticks INTEGER,
            last_observed_utc_ticks INTEGER,
            FOREIGN KEY (event_id) REFERENCES transient_event_identities(event_id)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS transient_candidate_sources (
            candidate_id TEXT NOT NULL,
            source_ordinal INTEGER NOT NULL CHECK (source_ordinal >= 0),
            evidence_id TEXT NOT NULL,
            raw_capture_row_id INTEGER NOT NULL,
            source_schema TEXT NOT NULL,
            locator_schema TEXT NOT NULL,
            locator_kind INTEGER NOT NULL,
            artifact_id TEXT NOT NULL,
            artifact_role INTEGER NOT NULL,
            artifact_variant TEXT NOT NULL,
            recipe_identity_sha256 TEXT NOT NULL CHECK (length(recipe_identity_sha256) = 64),
            checksum_sha256 TEXT NOT NULL CHECK (length(checksum_sha256) = 64),
            observation_started_utc_ticks INTEGER NOT NULL,
            observation_ended_utc_ticks INTEGER NOT NULL,
            timing_quality INTEGER NOT NULL,
            timing_source TEXT NOT NULL,
            timing_version TEXT NOT NULL,
            PRIMARY KEY (candidate_id, source_ordinal),
            UNIQUE (candidate_id, evidence_id),
            FOREIGN KEY (candidate_id) REFERENCES transient_candidates(candidate_id) ON DELETE CASCADE,
            FOREIGN KEY (raw_capture_row_id) REFERENCES raw_captures(raw_capture_row_id)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS transient_capture_work (
            raw_capture_row_id INTEGER PRIMARY KEY,
            lane_work_id INTEGER NOT NULL UNIQUE,
            mode TEXT NOT NULL CHECK (mode IN ('edge', 'hybrid')),
            required INTEGER NOT NULL CHECK (required IN (0, 1)),
            state TEXT NOT NULL CHECK (state IN ('pending', 'candidate_persisted', 'completed', 'quarantined', 'abandoned')),
            artifact_id TEXT NOT NULL UNIQUE,
            manifest_sha256 TEXT NOT NULL CHECK (length(manifest_sha256) = 64),
            created_unix_ms INTEGER NOT NULL,
            updated_unix_ms INTEGER NOT NULL,
            FOREIGN KEY (raw_capture_row_id) REFERENCES raw_captures(raw_capture_row_id),
            FOREIGN KEY (lane_work_id) REFERENCES capture_lane_work(work_id)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS transient_candidate_conflicts (
            conflict_id INTEGER PRIMARY KEY,
            candidate_id TEXT,
            event_id TEXT,
            reason TEXT NOT NULL,
            observed_unix_ms INTEGER NOT NULL
        ) STRICT;
        CREATE INDEX IF NOT EXISTS ix_transient_candidates_backlog
            ON transient_candidates(state, created_unix_ms, candidate_id);
        CREATE INDEX IF NOT EXISTS ix_transient_candidates_operator
            ON transient_candidates(created_unix_ms DESC, candidate_id DESC);
        CREATE INDEX IF NOT EXISTS ix_transient_candidate_sources_raw
            ON transient_candidate_sources(raw_capture_row_id, candidate_id);
        CREATE INDEX IF NOT EXISTS ix_transient_capture_work_backlog
            ON transient_capture_work(state, created_unix_ms, raw_capture_row_id);
        CREATE INDEX IF NOT EXISTS ix_transient_candidate_conflicts_observed
            ON transient_candidate_conflicts(observed_unix_ms, conflict_id);
        CREATE INDEX IF NOT EXISTS ix_transient_candidate_conflicts_candidate
            ON transient_candidate_conflicts(candidate_id, conflict_id);
        """ + "\n" + TransientObservationIndex.SchemaSql;

    private const string InsertCaptureSql = """
        INSERT INTO raw_captures(
            capture_id, raw_artifact_id, agent_id, capture_sequence,
            descriptor_sha256, manifest_sha256, payload_sha256, payload_length,
            payload_relative_path, sidecar_relative_path, manifest_json,
            exposure_started_unix_ms, durable_ingress_unix_ms, committed_unix_ms,
            state, retention_hold, evidence_origin)
        VALUES (
            $capture_id, $artifact_id, $agent_id, $capture_sequence,
            $descriptor_sha256, $manifest_sha256, $payload_sha256, $payload_length,
            $payload_path, $sidecar_path, $manifest_json,
            $exposure_started, $durable_ingress, $committed,
            $state, 1, $evidence_origin);
        """;

    private void LogIdleHistoryRetirementIfNeeded(
        TransientLanePressure.IdleHistoryRetirementResult retired,
        long incomingPayloadLength)
    {
        if (retired.RetiredCount > 0 && _logger is not null)
        {
            LogIdleTransientHistoryRetired(
                _logger,
                retired.RetiredCount,
                retired.RetiredBytes,
                incomingPayloadLength,
                _distributionOptions.OptionalMaximumPendingBytes);
        }
    }

    [LoggerMessage(
        EventId = 2252,
        Level = LogLevel.Information,
        Message = "Retired {RetiredCount} idle transient history frame(s) ({RetiredBytes} bytes) to admit {IncomingBytes}-byte capture under {MaximumBytes}-byte optional transient ceiling.")]
    private static partial void LogIdleTransientHistoryRetired(
        ILogger logger,
        int retiredCount,
        long retiredBytes,
        long incomingBytes,
        long maximumBytes);
}

[Serializable]
internal sealed class RawIngressConflictException : InvalidOperationException
{
    internal RawIngressConflictException()
    {
    }

    internal RawIngressConflictException(string message)
        : base(message)
    {
    }

    internal RawIngressConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
