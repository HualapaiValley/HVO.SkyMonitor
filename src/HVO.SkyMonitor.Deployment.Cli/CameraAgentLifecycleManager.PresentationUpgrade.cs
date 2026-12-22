using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment;

internal sealed partial class CameraAgentLifecycleManager
{
    private const string ConfigurationFileName = "camera-module.json";
    private const string PreviousConfigurationFileName = "previous-camera-module.json";
    private const string CandidateConfigurationFileName = "candidate-camera-module.json";
    private static readonly JsonSerializerOptions IndentedConfiguration = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions ConfigurationContractJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record ConfigurationFile(string Text, string Sha256, JsonObject Document)
    {
        internal JsonArray? Steps => (Document["pipeline"] as JsonObject)?["steps"] as JsonArray;
    }

    private sealed record ConfigurationTransition(ConfigurationFile Original, ConfigurationFile Candidate)
    {
        internal LifecycleConfigurationIdentity OriginalIdentity { get; } = ReadConfigurationIdentity(Original);
        internal LifecycleConfigurationIdentity CandidateIdentity { get; } = ReadConfigurationIdentity(Candidate);
    }

    private static LifecycleConfigurationIdentity ConfigurationIdentity(InstanceManifest record)
        => new(record.ConfigurationSha256, record.RigProfileSha256, record.ScheduleSha256,
            record.RigProfileName, record.RigProfileVersion, record.ScheduleSchemaVersion);

    private static LifecycleConfigurationIdentity ConfigurationIdentity(InstallationResult record)
        => new(record.ConfigurationSha256, record.RigProfileSha256, record.ScheduleSha256,
            record.RigProfileName, record.RigProfileVersion, record.ScheduleSchemaVersion);

    private static LifecycleConfigurationIdentity ReadConfigurationIdentity(ConfigurationFile file)
    {
        try
        {
            if (file.Document["rig"]?.Deserialize<CameraRigConfig>(ConfigurationContractJson) is { } rig &&
                file.Document["schedule"]?.Deserialize<CaptureScheduleDefinition>(ConfigurationContractJson) is { } schedule)
                return new(file.Sha256, LowerSha256(CameraRigProfileIdentity.ComputeSha256(rig)),
                    LowerSha256(CaptureScheduleContract.ComputeSha256(schedule)),
                    rig.Sensor.Name, rig.ProfileVersion, schedule.SchemaVersion);
        }
        catch (JsonException exception)
        {
            throw InstallerException.Refused("camera-module.json has an unreadable rig or capture schedule. Correct the configuration before retrying cameraagent upgrade.", exception);
        }
        throw InstallerException.Refused("camera-module.json must include its rig and capture schedule before cameraagent upgrade can migrate its presentation steps.");
    }

    private static string LowerSha256(string value) => Convert.ToHexStringLower(Convert.FromHexString(value));

    private static string ConfigurationPath(InstallationPaths paths) => Path.Combine(paths.ConfigRoot, ConfigurationFileName);

    private static async Task<ConfigurationFile?> ReadConfigurationFileAsync(
        string path, CancellationToken cancellationToken, bool retained = false)
    {
        if (NativeLinux.TryGetNodeIdentity(path) is null) return null;
        // An operator may have edited the live configuration with ordinary file permissions.
        await using var stream = retained ? SafeFileSystem.OpenOwnerFileRead(path) : SafeFileSystem.OpenRegularFileRead(path);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        return ParseConfigurationFile(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
    }

    private static ConfigurationFile ParseConfigurationFile(string text)
    {
        try
        {
            using var parsed = JsonDocument.Parse(text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (JsonObject.Create(parsed.RootElement.Clone()) is { } document)
                return new(text, LowerSha256(CaptureContractJson.ComputeCanonicalJsonSha256(parsed.RootElement)), document);
        }
        catch (JsonException exception)
        {
            throw InstallerException.Refused("camera-module.json is unreadable. Restore valid JSON from a backup before retrying cameraagent upgrade.", exception);
        }
        throw InstallerException.Refused("camera-module.json must contain a JSON object. Restore it from a backup before retrying cameraagent upgrade.");
    }

    private static bool HasRetiredPresentation(JsonArray steps)
        => steps.OfType<JsonObject>().Any(step =>
            InstallerPresentationGraph.IsRetiredLayer(InstallerPresentationGraph.StringValue(step["type"])));

    private static ConfigurationFile? MigratePresentation(ConfigurationFile file, Guid instanceId)
    {
        if (file.Document["pipeline"] is not JsonObject pipeline ||
            MigratePresentationPipeline(pipeline, instanceId) is not { } migratedPipeline)
            return null;

        var migrated = (JsonObject)file.Document.DeepClone();
        migrated["pipeline"] = migratedPipeline;
        return ParseConfigurationFile(migrated.ToJsonString(IndentedConfiguration));
    }

    internal static JsonObject? MigratePresentationPipeline(JsonObject pipeline, Guid instanceId)
    {
        if (pipeline["steps"] is not JsonArray steps || !HasRetiredPresentation(steps)) return null;
        if (InstallerPresentationGraph.StringValue(pipeline["schemaVersion"]) != CapturePipelineSchemaVersions.ExplicitV2 ||
            steps.Any(static step => step is not JsonObject) ||
            InstallerPresentationGraph.MatchLegacy(steps.Cast<JsonObject>().ToArray()) is not { } replacements)
            throw CameraConfigurationRefusals.CustomRetiredPresentation(instanceId);

        var migrated = (JsonObject)pipeline.DeepClone();
        var migratedSteps = migrated["steps"]!.AsArray();
        for (var index = 0; index < migratedSteps.Count; index++)
        {
            var id = InstallerPresentationGraph.StringValue(migratedSteps[index]!["id"])!;
            if (replacements.TryGetValue(id, out var replacement))
                migratedSteps[index] = InstallerPresentationGraph.ToJson(replacement);
        }
        return migrated;
    }

    private static bool Registered(ConfigurationFile file) =>
        file.Document["centeredExposure"] is JsonObject exposure &&
        InstallerPresentationGraph.StringValue(exposure["stackPreset"]) == CenteredExposureProfile.RegisteredStack;

    private static ConfigurationFile RegisteredConfiguration(ConfigurationFile file)
    {
        var candidate = (JsonObject)file.Document.DeepClone();
        CameraConfiguration.ApplyRegisteredStack(candidate);
        return ParseConfigurationFile(candidate.ToJsonString(IndentedConfiguration));
    }

    private static bool MatchesTransition(ConfigurationFile original, ConfigurationFile candidate, Guid instanceId)
        => Registered(candidate) && !Registered(original)
            ? RegisteredConfiguration(original).Sha256 == candidate.Sha256
            : MigratePresentation(original, instanceId)?.Sha256 == candidate.Sha256;

    private static async Task<ConfigurationTransition?> PlanConfigurationTransitionAsync(
        InstallationPaths paths, InstanceManifest manifest, ImageInstallationIdentity candidate, DockerClient docker,
        bool rollback, CancellationToken cancellationToken, ReleaseImageCapabilities? release = null,
        string? stackPreset = null, bool beforeImport = false)
    {
        if (!rollback)
        {
            var current = await ReadConfigurationFileAsync(ConfigurationPath(paths), cancellationToken).ConfigureAwait(false);
            if (stackPreset is not null)
            {
                if (current is null || current.Sha256 != manifest.ConfigurationSha256)
                    throw InstallerException.Refused("Restore the recorded camera-module.json before switching stack presets.");
                // A previous image cannot consume the new retained capture profiles. Upgrade the
                // runtime first so the retained rollback target understands both profile forms.
                if (manifest.Image.ImageId != candidate.ImageId)
                    throw InstallerException.Refused("Upgrade the image first, then repeat the upgrade on the active image with --stack-preset.");
                await CameraConfiguration.RequireStackSupportAsync(docker, candidate.ImmutableReference, cancellationToken,
                    beforeImport ? release : null).ConfigureAwait(false);
                return Registered(current) ? null : new(current, RegisteredConfiguration(current));
            }
            if (current is not null && Registered(current))
            {
                await CameraConfiguration.RequireStackSupportAsync(docker, candidate.ImmutableReference, cancellationToken,
                    beforeImport ? release : null).ConfigureAwait(false);
                return null;
            }
            if (current?.Steps is not { } steps || !HasRetiredPresentation(steps)) return null;

            // Earlier releases keep their existing re-run contract. The beta.4 target declares the
            // current presentation generation, including dynamic Frame Facts preview geometry.
            var label = release?.ConfigurationDefaults;
            if (label is null)
            {
                (_, label) = await docker.TryReadImageLabelAsync(candidate.ImmutableReference, CameraConfigurationDefaults.ImageLabel,
                    cancellationToken).ConfigureAwait(false);
            }
            if (CameraConfigurationDefaults.DeclaredByImage(label) < InstallerPresentationGraph.PreviewGeometryGeneration)
                return null;

            return new(current, MigratePresentation(current, manifest.InstanceId)!);
        }

        if (manifest.PreviousStateSnapshot is not { } previous) return null;
        var previousRoot = Path.Combine(paths.OperationsRoot, "lifecycle", previous.OperationId.ToString("D"));
        var priorCandidate = await ReadConfigurationFileAsync(Path.Combine(previousRoot, CandidateConfigurationFileName),
            cancellationToken, retained: true).ConfigureAwait(false);
        if (priorCandidate is null || priorCandidate.Sha256 != manifest.ConfigurationSha256) return null;
        var live = await ReadConfigurationFileAsync(ConfigurationPath(paths), cancellationToken).ConfigureAwait(false);
        if (live?.Sha256 != priorCandidate.Sha256)
            throw InstallerException.Refused("camera-module.json changed after the image upgrade. Back up the edits and restore the configuration used by the current image before rolling back.");
        var priorOriginal = await ReadConfigurationFileAsync(Path.Combine(previousRoot, PreviousConfigurationFileName),
            cancellationToken, retained: true).ConfigureAwait(false);
        if (priorOriginal is null ||
            !MatchesTransition(priorOriginal, priorCandidate, manifest.InstanceId) &&
            !MatchesTransition(priorCandidate, priorOriginal, manifest.InstanceId))
            throw new InstallerException("The previous image's camera-module.json backup cannot be verified.");
        return new(live, priorOriginal);
    }

    private static async Task<ConfigurationTransition?> ReadConfigurationTransitionAsync(
        string operationRoot, LifecycleOperationState operation, CancellationToken cancellationToken)
    {
        if (operation.ConfigurationChange is not { } change) return null;
        var original = await ReadConfigurationFileAsync(Path.Combine(operationRoot, PreviousConfigurationFileName),
            cancellationToken, retained: true).ConfigureAwait(false);
        var candidate = await ReadConfigurationFileAsync(Path.Combine(operationRoot, CandidateConfigurationFileName),
            cancellationToken, retained: true).ConfigureAwait(false);
        if (original is null || candidate is null || original.Sha256 != change.OriginalFileSha256)
            throw new InstallerException("The camera-module.json recovery files do not match the retained image operation.");
        var transition = new ConfigurationTransition(original, candidate);
        if (transition.CandidateIdentity != change.Candidate)
            throw new InstallerException("The camera-module.json recovery files do not match the retained image operation.");
        return transition;
    }

    private static async Task PublishConfigurationAsync(
        InstallationPaths paths, ConfigurationFile expected, ConfigurationFile target, CancellationToken cancellationToken)
    {
        var path = ConfigurationPath(paths);
        var current = await ReadConfigurationFileAsync(path, cancellationToken).ConfigureAwait(false);
        if (current?.Sha256 == target.Sha256) return;
        if (current?.Sha256 != expected.Sha256)
            throw new InstallerException("camera-module.json changed during the image operation. Preserve the edited file and restore the expected configuration from the operation's backup before resuming.");
        SafeFileSystem.WriteTextAtomic(path, target.Text);
    }

    internal static GeneratedConfiguration RecognizeMigratedPresentation(GeneratedConfiguration historical)
    {
        var file = ParseConfigurationFile(historical.Json);
        var migrated = MigratePresentation(file, Guid.Empty);
        return migrated is null ? historical : historical with { Json = migrated.Text, Sha256 = migrated.Sha256 };
    }

    private static bool ValidConfigurationIdentity(LifecycleConfigurationIdentity identity)
        => IsSha256(identity.ConfigurationSha256) && IsSha256(identity.RigProfileSha256) &&
            IsSha256(identity.ScheduleSha256) && !string.IsNullOrWhiteSpace(identity.RigProfileName) &&
            !string.IsNullOrWhiteSpace(identity.RigProfileVersion) && !string.IsNullOrWhiteSpace(identity.ScheduleSchemaVersion);
}
