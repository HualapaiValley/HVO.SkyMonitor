using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.AgentCore;

public sealed record CameraModuleConfig(
    ObservatoryLocation Observatory,
    CameraModuleDescriptor Module,
    CameraRigConfig Rig,
    CapturePipelineConfig Pipeline,
    string? AgentId = null)
{
    /// <summary>Gets processing steps retained only for replaying pre-pipeline durable envelopes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CaptureProcessingStepConfig>? ProcessingSteps { get; init; }

    /// <summary>Gets the validated immutable deployment location selected for this process lifetime.</summary>
    [JsonIgnore]
    public DeploymentLocationSnapshot? DeploymentLocation { get; init; }

    /// <summary>Gets whether durable replay intentionally removed precise deployment coordinates.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DeploymentLocationRedacted { get; init; }

    /// <summary>Gets the optional local capture schedule carried by this immutable configuration revision.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CaptureScheduleDefinition? Schedule { get; init; }

    /// <summary>Explicitly selects the centered exposure execution contract for one camera.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CenteredExposureProfile? CenteredExposure { get; init; }

    /// <summary>Gets the active coordinates, preferring the validated versioned snapshot.</summary>
    public ObservatoryLocation ResolveObservatory(DateTimeOffset? effectiveUtc = null)
    {
        if (DeploymentLocation is not { } location)
        {
            return Observatory;
        }
        if (effectiveUtc.HasValue && !location.IsEffectiveAt(effectiveUtc.Value))
        {
            throw new InvalidOperationException("Deployment location is not effective for the capture time.");
        }
        return location.ToObservatoryLocation();
    }

    public string ModuleType => Module?.Type ?? throw new InvalidOperationException("Camera module type must be specified.");

    public JsonElement? ModuleOptions => Module?.Options;

}

public sealed record CameraModuleDescriptor(
    string Type,
    JsonElement? Options = null);

public sealed record CapturePipelineConfig(
    [property: JsonRequired] IReadOnlyList<CaptureProcessingStepConfig> Steps,
    [property: JsonRequired] string SchemaVersion = CapturePipelineSchemaVersions.ExplicitV2,
    [property: JsonRequired]
    CapturePipelineDependencyPolicy DependencyPolicy = CapturePipelineDependencyPolicy.RejectEnabledHardDependent)
{
    public static CapturePipelineConfig Empty { get; } = new(Array.Empty<CaptureProcessingStepConfig>());
}

public static class CapturePipelineSchemaVersions
{
    public const string LegacyV1 = "cameraagent-capture-pipeline-v1";
    public const string ExplicitV2 = "cameraagent-capture-pipeline-v2";
}

[JsonConverter(typeof(JsonStringEnumConverter<CapturePipelineDependencyPolicy>))]
public enum CapturePipelineDependencyPolicy
{
    [System.Text.Json.Serialization.JsonStringEnumMemberName("legacy-inference-v1")]
    LegacyInference,

    /// <summary>Retained for reading and verifying v0.10.0-beta.1 configurations and durable records.</summary>
    [JsonStringEnumMemberName("reject-enabled-dependent-v1")]
    Beta1RejectEnabledDependent = 1,

    [System.Text.Json.Serialization.JsonStringEnumMemberName("reject-enabled-hard-dependent-v1")]
    RejectEnabledHardDependent = 2
}

public static class CapturePipelineDependencyPolicies
{
    /// <summary>Gets the policy used at runtime for an already loaded configuration or revision.</summary>
    public static CapturePipelineDependencyPolicy ForLoadedPolicy(CapturePipelineDependencyPolicy policy)
        => policy == CapturePipelineDependencyPolicy.Beta1RejectEnabledDependent
            ? CapturePipelineDependencyPolicy.RejectEnabledHardDependent
            : policy;
}

public sealed record CaptureProcessingStepConfig(
    string Type,
    string? Id = null,
    int? Order = null,
    JsonElement? Options = null,
    IReadOnlyList<string>? DependsOn = null,
    bool Required = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CaptureProcessingPublicationPolicy? Publication = null);

public sealed record CaptureProcessingPublicationPolicy(
    [property: JsonRequired] CaptureProcessingPersistenceMode Persistence);

public enum CaptureProcessingPersistenceMode
{
    [JsonStringEnumMemberName("memory-only")]
    MemoryOnly,

    [JsonStringEnumMemberName("durable-local")]
    DurableLocal
}
