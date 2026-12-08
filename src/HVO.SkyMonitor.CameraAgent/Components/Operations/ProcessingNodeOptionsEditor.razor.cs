using System.Globalization;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class ProcessingNodeOptionsEditor : ComponentBase
{
    // Exclude "enabled" across both v2 (NodeEnabled) and retained legacy v1 (options.enabled) graphs
    // so resetting node configuration options never silently re-enables a disabled pipeline step.
    private static readonly HashSet<string> NodeEnabledKeys = new(StringComparer.Ordinal) { "enabled" };

    [Parameter, EditorRequired] public string IdPrefix { get; set; } = string.Empty;
    [Parameter, EditorRequired] public ProcessingNodeOptionsForm Form { get; set; } = default!;
    [Parameter] public EventCallback Changed { get; set; }
    [Parameter] public bool? NodeEnabled { get; set; }
    [Parameter] public EventCallback<bool> NodeEnabledChanged { get; set; }
    [Parameter] public IReadOnlySet<string>? Fields { get; set; }
    [Parameter] public bool ShowResetToDefaults { get; set; }
    [Parameter] public string? DeepSkyAnchorId { get; set; }

    private static readonly HashSet<string> ProjectedSceneManagedKeys = new(StringComparer.Ordinal)
        { "enabled", "maximumMagnitude", "maximumResults", "constellationIds" };
    private static readonly HashSet<string> SceneStyleManagedKeys = new(StringComparer.Ordinal)
        { "enabled", "maximumLabelMagnitude", "constellationIds" };

    private IReadOnlySet<string> ExcludedKeys => ResetExcludedKeys(Form.Descriptor.StepAlias);

    internal static IReadOnlySet<string> ResetExcludedKeys(string stepAlias) => stepAlias switch
    {
        "ProjectedScene" => ProjectedSceneManagedKeys,
        SceneStylePresentation.StepAlias => SceneStyleManagedKeys,
        _ => NodeEnabledKeys
    };

    private bool CanResetToDefaults
        => Form.HasNonDefaultValuesExcluding(ExcludedKeys);

    // Preserve the node's enabled state and values owned by Scene settings.
    private async Task ResetAllToDefaultsAsync()
    {
        Form.ResetAllToDefaultsExcluding(ExcludedKeys);
        await Changed.InvokeAsync().ConfigureAwait(false);
    }

    private async Task ToggleChangedAsync(string key, bool value)
    {
        if (key == "enabled" && NodeEnabled.HasValue)
        {
            if (NodeEnabled.Value != value)
            {
                await NodeEnabledChanged.InvokeAsync(value).ConfigureAwait(false);
            }
        }
        else
        {
            await ChangedAsync(key, value.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }
    }

    private async Task ChangedAsync(string key, string value)
    {
        Form.Set(key, value);
        await Changed.InvokeAsync().ConfigureAwait(false);
    }

    private async Task CollectionChangedAsync(Action edit)
    {
        edit();
        await Changed.InvokeAsync().ConfigureAwait(false);
    }

    private static string? Bounds(ProcessingOptionDescriptor option) => option.Kind switch
    {
        ProcessingOptionKind.WholeNumber or ProcessingOptionKind.NullableWholeNumber => string.Create(CultureInfo.InvariantCulture, $"{option.MinimumWholeNumber}–{option.MaximumWholeNumber} {option.Unit}."),
        ProcessingOptionKind.RealNumber or ProcessingOptionKind.NullableRealNumber => string.Create(CultureInfo.InvariantCulture, $"{option.MinimumRealNumber}–{option.MaximumRealNumber} {option.Unit}."),
        ProcessingOptionKind.TextCollection => $"Maximum {option.MaximumItems} items, {option.MaximumLength} characters per item.",
        ProcessingOptionKind.EnumCollection when option.MaximumItems is { } maximum => $"Maximum {maximum} supported selections.",
        ProcessingOptionKind.ChoiceCollection => $"Maximum {option.MaximumItems} unique supported selections.",
        ProcessingOptionKind.Color => "Use #RRGGBB or the colour picker.",
        ProcessingOptionKind.Text when option.MaximumLength.HasValue => $"Maximum {option.MaximumLength} characters.",
        _ => null
    };
}
