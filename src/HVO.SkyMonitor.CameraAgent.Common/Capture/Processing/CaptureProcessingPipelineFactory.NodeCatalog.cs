using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal sealed partial class CaptureProcessingPipelineFactory
{
    private CaptureProcessingCatalogNode[] BuildNodeCatalog(
        Dictionary<string, CaptureProcessingStepConfig> steps,
        List<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> enabled,
        CaptureProcessingGraphCompilation compilation)
    {
        var enabledById = enabled.ToDictionary(static item => item.Step.Name, StringComparer.OrdinalIgnoreCase);
        var disabledMetadata = new Dictionary<string, ICaptureProcessingStep?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return steps.Select(entry =>
            {
                var (id, config) = entry;
                var producerIds = (config.DependsOn ?? []).Select(CanonicalId).ToArray();
                var optional = ResolveOptionalInputs(id, config, producerIds);
                var dependencies = producerIds.Select(producer => new CaptureProcessingCatalogDependency(
                    producer, !optional.Contains(producer) && !IsSupplementaryAstrometryInput(config, producer))).ToArray();
                return new CaptureProcessingCatalogNode(CanonicalId(id), config.Type, config.Enabled != false, dependencies);
            }).ToArray();
        }
        finally
        {
            foreach (var disposable in disabledMetadata.Values.OfType<IDisposable>())
            {
                disposable.Dispose();
            }
        }

        string CanonicalId(string id)
            => IsRawDependency(id) ? "$raw" : enabledById.GetValueOrDefault(id).Step?.Name ??
                (steps.TryGetValue(id, out var config) ? StepId(config) : id);

        HashSet<string> ResolveOptionalInputs(string id, CaptureProcessingStepConfig config, string[] producerIds)
        {
            if (!_registrationsByCanonicalAlias.TryGetValue(config.Type, out var registration) ||
                !typeof(IRequiredCaptureProcessingDependencies).IsAssignableFrom(registration.ImplementationType) ||
                DescribeStep(id) is not IRequiredCaptureProcessingDependencies typed ||
                typed.DependencyRequirements.All(static requirement => requirement.Required) ||
                typed is not ICenteredRawPrimaryCaptureProcessingStep && producerIds.Any(IsRawDependency))
            {
                return [];
            }

            var producedIds = producerIds.Where(static producer => !IsRawDependency(producer)).ToArray();
            var producers = producedIds.Select(DescribeStep).OfType<ICaptureProcessingGraphStep>().ToArray();
            return producers.Length == producedIds.Length &&
                TryAssignRequiredDependencies(producers, typed.DependencyRequirements, out var optional)
                ? optional.Select(index => producedIds[index]).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
        }

        bool IsSupplementaryAstrometryInput(CaptureProcessingStepConfig consumer, string producerId)
            => _registrationsByCanonicalAlias.GetValueOrDefault(consumer.Type)?.ImplementationType is { } consumerType &&
               (consumerType == typeof(SiloCaptureProcessingStep) || consumerType == typeof(TelemetryCaptureProcessingStep)) &&
               steps.TryGetValue(producerId, out var producer) && !producer.Required &&
               _registrationsByCanonicalAlias.GetValueOrDefault(producer.Type)?.ImplementationType is { } producerType &&
               typeof(MeasuredAstrometryCaptureProcessingStep).IsAssignableFrom(producerType);

        ICaptureProcessingStep? DescribeStep(string id)
        {
            if (enabledById.TryGetValue(id, out var item))
            {
                return item.Step;
            }
            if (disabledMetadata.TryGetValue(id, out var described))
            {
                return described;
            }
            if (!steps.TryGetValue(id, out var config) || !_registrationsByCanonicalAlias.ContainsKey(config.Type))
            {
                return null;
            }
            // Options can select ports and output variants. Inspect a disabled step only as metadata.
            try
            {
                described = CreateStep(config, new(StringComparer.OrdinalIgnoreCase), true, compilation, out _);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                JsonException or NotSupportedException or ValidationException or OptionsValidationException)
            {
                // An unresolvable disabled definition supplies no evidence that an edge is optional.
            }
            disabledMetadata.Add(id, described);
            return described;
        }
    }

    private static string StepId(CaptureProcessingStepConfig config)
        => string.IsNullOrWhiteSpace(config.Id) ? config.Type : config.Id.Trim();

    private static void ApplyDependencyPolicy(
        IReadOnlyList<CaptureProcessingCatalogNode> catalog,
        Dictionary<string, CaptureProcessingCatalogNode> catalogById,
        List<(CaptureProcessingStepConfig Config, ICaptureProcessingStep Step)> enabled)
    {
        var disabledIds = catalog.Where(static node => !node.Enabled).Select(static node => node.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (disabledIds.Count == 0)
        {
            return;
        }

        var requiredConsumers = catalog.Where(static node => node.Enabled)
            .SelectMany(node => node.Dependencies.Where(static edge => edge.Required)
                .Select(edge => (edge.ProducerId, node.Id)))
            .ToLookup(static edge => edge.ProducerId, static edge => edge.Id, StringComparer.OrdinalIgnoreCase);
        var conflicts = disabledIds.Order(StringComparer.Ordinal)
            .Select(disabled => new CaptureProcessingDisabledDependencyConflict(disabled, FindBlockers(disabled)))
            .Where(static conflict => conflict.BlockingDependents.Count > 0).ToArray();
        if (conflicts.Length > 0)
        {
            throw new CaptureProcessingDisabledDependencyException(
                CapturePipelineDependencyPolicy.RejectEnabledHardDependent, conflicts);
        }

        for (var index = 0; index < enabled.Count; index++)
        {
            var (config, step) = enabled[index];
            if (catalogById[step.Name].Dependencies.Any(edge => disabledIds.Contains(edge.ProducerId)))
            {
                enabled[index] = (config with
                {
                    DependsOn = config.DependsOn!.Where(dependency => !disabledIds.Contains(dependency)).ToArray()
                }, step);
            }
        }

        string[] FindBlockers(string disabled)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<string>(requiredConsumers[disabled]);
            while (pending.TryDequeue(out var dependent))
            {
                if (visited.Add(dependent))
                {
                    foreach (var successor in requiredConsumers[dependent])
                    {
                        pending.Enqueue(successor);
                    }
                }
            }
            return visited.Order(StringComparer.Ordinal).ToArray();
        }
    }
}
