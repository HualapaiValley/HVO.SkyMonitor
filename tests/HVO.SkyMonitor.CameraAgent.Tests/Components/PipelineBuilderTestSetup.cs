using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

internal static class PipelineBuilderTestSetup
{
    internal static readonly string[] Aliases = BuilderModuleCatalog.Modules.Where(static module => !module.IsHost &&
            !BuilderModuleCatalog.IsSystem(module.Alias) && module.Alias is not (BuilderModuleCatalog.Raw or BuilderModuleCatalog.Splitter))
        .Select(static module => module.Alias).ToArray();

    internal static CapturePipelineConfig WithSpine(CapturePipelineConfig pipeline)
    {
        var draft = BuilderDraft.Open(pipeline, "test", "1", null, null, Aliases);
        draft.Repairs.Clear();
        // Supply the spine for tests targeting option behavior. Keep the original fixture's steps verbatim.
        var restored = BuilderDraft.Start(Aliases);
        Assert.IsTrue(restored.TryCompile(out var starter, out _));
        var original = pipeline.Steps.Select(step => step.Id ?? step.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var spine = draft.Nodes.Where(static node => node.Slot == BuilderSlot.Spine && node.IsGraphStep)
            .Select(static node => node.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allowed = original.Concat(spine).Append("$raw").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fixedIds = BuilderModuleCatalog.Spine.Where(static step => step.Alias != "Storage")
            .ToDictionary(static step => step.Id, step => draft.Nodes.First(node => node.Slot == BuilderSlot.Spine && node.Module.Alias == step.Alias).Id,
                StringComparer.OrdinalIgnoreCase);
        var additions = starter.Steps.Where(step => spine.Contains(step.Id!) && !original.Contains(step.Id!))
            .Select(step => step with
            {
                DependsOn = step.DependsOn!.Select(input => fixedIds.GetValueOrDefault(input, input))
                .Where(allowed.Contains).DefaultIfEmpty("$raw").ToArray()
            });
        return pipeline with { Steps = [.. pipeline.Steps, .. additions] };
    }

    internal static IRenderedComponent<ProcessingGraphEditorPage> RenderBuilder(BunitContext context,
        ProcessingExecutionPagesTests.GraphUiService? service = null, string? node = null, bool completeSpine = true)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        service ??= (ProcessingExecutionPagesTests.GraphUiService)context.Services.GetRequiredService<ICameraAgentProcessingGraphUiService>();
        service.StepAliases = Aliases;
        if (completeSpine && service.RevisionDetail is { } detail)
            service.RevisionDetail = detail with { Pipeline = WithSpine(detail.Pipeline) };

        var navigation = context.Services.GetRequiredService<NavigationManager>();
        if (node is not null || !navigation.Uri.Contains("section=", StringComparison.Ordinal))
        {
            if (node is null && service.RevisionDetail?.Pipeline.Steps is { Count: > 0 } steps)
                node = steps[0].Id ?? steps[0].Type;
            if (node is not null)
                navigation.NavigateTo(navigation.GetUriWithQueryParameter("node", node));
        }
        return context.Render<ProcessingGraphEditorPage>();
    }

    internal static void ValidateBuilder(this IRenderedComponent<ProcessingGraphEditorPage> cut, bool expectEnabled = true)
    {
        var button = cut.Find("#builder-validate");
        Assert.AreEqual(!expectEnabled, button.HasAttribute("disabled"),
            expectEnabled ? "Expected Validate to be enabled." : "Expected Validate to be disabled.");
        if (expectEnabled)
            button.Click();
    }
}
