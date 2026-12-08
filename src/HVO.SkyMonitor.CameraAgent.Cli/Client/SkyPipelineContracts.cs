using System.Text.Json;
using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.CameraAgent.Cli.Client;

internal static class SkyPipelineRoutes
{
    public const string Registry = "api/v1/operations/processing-graphs";
    public const string Catalog = Registry + "/catalog";
    public const string Preview = Registry + "/preview";
    public const string Revisions = Registry + "/revisions";
    public const string DisabledDependencyCode = "processing-graph.disabled-required-dependency";

    public static string Revision(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..")
            throw new SkyCliUsageException("A processing graph revision ID is required.");

        return Revisions + "/" + Uri.EscapeDataString(id);
    }
}

internal enum SkyPipelineLifecycle
{
    Draft,
    Validated,
    Active,
    Retired
}

internal sealed record SkyPipelineRevision(
    [property: JsonRequired] string RevisionId,
    [property: JsonRequired] string Name,
    [property: JsonRequired] string Revision,
    [property: JsonRequired] SkyPipelineLifecycle Lifecycle);

internal sealed record SkyPipelineRegistry(
    [property: JsonRequired] long StateVersion,
    [property: JsonRequired] string ActiveRevisionId,
    [property: JsonRequired] IReadOnlyList<SkyPipelineRevision> Revisions);

internal sealed record SkyPipelineRevisionDetail(
    [property: JsonRequired] SkyPipelineRevision State,
    [property: JsonRequired] JsonElement Pipeline,
    [property: JsonRequired] JsonElement Definition);

internal sealed record SkyPipelineDocument(
    string? Name,
    string? Revision,
    JsonElement Pipeline,
    string? Reason = null,
    [property: JsonPropertyName("x-builderLayout"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? BuilderLayout = null);

internal sealed record SkyPipelineLifecycleRequest(long? ExpectedVersion, string? Reason);

internal sealed record SkyPipelineDisabledDependency(
    [property: JsonRequired] string DisabledNodeId,
    [property: JsonRequired] IReadOnlyList<string> BlockingDependents);

internal sealed record SkyPipelineDependencyProblem(
    [property: JsonRequired] string DependencyPolicy,
    [property: JsonRequired] IReadOnlyList<SkyPipelineDisabledDependency> Conflicts);
