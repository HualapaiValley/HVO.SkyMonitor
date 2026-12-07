using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;

public sealed partial class BuilderOptionsInspector
{
    private static readonly HashSet<string> NodeEnabledKeys = new(StringComparer.Ordinal) { "enabled" };
    private bool _expanded;
    private bool _collapsed;
    private int _accordionGeneration;

    [Parameter, EditorRequired] public ProcessingNodeOptionsForm Form { get; set; } = default!;
    [Parameter, EditorRequired] public string IdPrefix { get; set; } = "";
    [Parameter] public string? SelectedSection { get; set; }
    [Parameter] public bool? NodeEnabled { get; set; }
    [Parameter] public EventCallback<bool> NodeEnabledChanged { get; set; }
    [Parameter] public EventCallback Changed { get; set; }

    private IEnumerable<IGrouping<string, ProcessingOptionDescriptor>> Groups()
        => Form.Descriptor.Options.Where(option => NodeEnabled.HasValue || option.Key != "enabled").GroupBy(option => ProcessingNodeSectionRegistry.FeatureForOption(Form.Descriptor.StepAlias, option));

    private string Anchor(string title)
        => title switch
        {
            "Stars" when Form.Descriptor.StepAlias == SceneStylePresentation.StepAlias => "scene-overlay",
            "Constellations" when Form.Descriptor.StepAlias == SceneStylePresentation.StepAlias => "constellations",
            "Deep sky" when Form.Descriptor.StepAlias == SceneStylePresentation.StepAlias => "deep-sky",
            _ => IdPrefix + "-" + title.Replace(' ', '-')
        };

    private bool IsSelected(string anchor)
        => anchor == SelectedSection || ProcessingNodeSectionRegistry.MatchesSection(SelectedSection ?? "", Form.Descriptor.StepAlias) &&
            Form.Descriptor.StepAlias != SceneStylePresentation.StepAlias;

    private void Expand(bool expand)
    {
        _expanded = expand;
        _collapsed = !expand;
        _accordionGeneration++;
    }

    private async Task ResetAsync()
    {
        Form.ResetAllToDefaultsExcluding(NodeEnabledKeys);
        await Changed.InvokeAsync();
    }
}
