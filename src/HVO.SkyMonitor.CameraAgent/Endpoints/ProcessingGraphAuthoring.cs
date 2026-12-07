using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

internal static class ProcessingGraphAuthoring
{
    // A Splitter is an editor routing node with one input. Resolve every routing node, including
    // unused ones, before stripping it so an invalid routing definition cannot disappear on save.
    internal static CapturePipelineConfig Normalize(CapturePipelineConfig? pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        if (pipeline.Steps is null || pipeline.Steps.Any(static step => step is null || string.IsNullOrWhiteSpace(step.Type) ||
                step.DependsOn?.Any(string.IsNullOrWhiteSpace) == true))
            throw new ArgumentException("The candidate must supply typed processing steps.", nameof(pipeline));

        if (!pipeline.Steps.Any(IsSplitter))
            return pipeline;

        var steps = new Dictionary<string, CaptureProcessingStepConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in pipeline.Steps)
        {
            var id = string.IsNullOrWhiteSpace(step.Id) ? step.Type.Trim() : step.Id.Trim();
            if (string.Equals(id, "$raw", StringComparison.OrdinalIgnoreCase) || !steps.TryAdd(id, step))
                throw new ProcessingGraphRoutingException("Splitter routing requires unique processing node IDs and reserves '$raw' for the capture source.");
        }

        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, step) in steps)
        {
            if (!IsSplitter(step) || resolved.ContainsKey(id))
                continue;

            var path = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var producerId = id;
            while (steps.TryGetValue(producerId, out var producer) && IsSplitter(producer))
            {
                if (resolved.TryGetValue(producerId, out var source))
                {
                    producerId = source;
                    break;
                }
                if (!path.Add(producerId))
                    throw new ProcessingGraphRoutingException("The processing graph contains a Splitter dependency cycle.");
                if (producer.Enabled == false || producer.DependsOn is not [var input] || string.IsNullOrWhiteSpace(input))
                    throw new ProcessingGraphRoutingException("Each Splitter must be enabled and have exactly one input.");
                producerId = input.Trim();
            }
            if (!string.Equals(producerId, "$raw", StringComparison.OrdinalIgnoreCase) && !steps.ContainsKey(producerId))
                throw new ProcessingGraphRoutingException("A Splitter input references a missing processing node.");

            foreach (var splitter in path)
                resolved.Add(splitter, producerId);
        }

        return pipeline with
        {
            Steps = pipeline.Steps.Where(static step => !IsSplitter(step)).Select(step =>
                step.DependsOn is { } dependencies && dependencies.Any(IsRoutingReference)
                    ? step with
                    {
                        DependsOn = dependencies.Select(dependency => IsRoutingReference(dependency)
                                ? resolved[dependency.Trim()] : dependency.Trim())
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    }
                    : step).ToArray()
        };

        bool IsRoutingReference(string? dependency) => dependency is not null && resolved.ContainsKey(dependency.Trim());
    }

    private static bool IsSplitter(CaptureProcessingStepConfig step)
        => string.Equals(step.Type.Trim(), "Splitter", StringComparison.OrdinalIgnoreCase);
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1032:Implement standard exception constructors",
    Justification = "The boundary maps only the fixed routing validation messages to callers.")]
internal sealed class ProcessingGraphRoutingException(string message) : InvalidOperationException(message);
