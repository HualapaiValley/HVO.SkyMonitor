using HVO.SkyMonitor.CameraAgent.Components.Operations;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace HVO.SkyMonitor.CameraAgent.Components.Pages;

public sealed partial class ProcessingGraphEditorPage : ComponentBase, IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private BuilderDraft? _draft;
    private BuilderNode? _selected;
    private BuilderNode? _wireSource;
    private BuilderNode? _draggedNode;
    private BuilderModule? _draggedModule;
    private BuilderModule? _placing;
    private string _search = "";
    private bool _presentationSelected;
    private bool _showDetails;
    private bool _loading;
    private bool _busy;
    private string? _initialFrom;
    private bool _loadedFromSection;
    private string? _message;
    private string? _missingSection;
    private string? _openSection;
    private bool _isError;
    private bool _validationRejected;
    private CaptureProcessingPlanPreview? _plan;
    private CapturePipelineConfig? _validatedPipeline;
    private IReadOnlyList<CaptureProcessingCatalogNode> _catalog = [];
    private IReadOnlyList<CaptureProcessingDisabledDependencyConflict> _conflicts = [];
    private CameraAgentAutomationGraphUsage _automationUsage = new(null, []);
    private bool _automationUsageUnavailable;
    private IReadOnlyList<NightlyProductSourceChoice>? _draftStillSources;
    private long _checkedSourceGeneration = -1;
    private ProcessingGraphRevisionState? _saved;
    private readonly Stack<BuilderDraft.EditState> _undo = new();
    private readonly Stack<BuilderDraft.EditState> _redo = new();
    private BuilderDraft.EditState? _editState;
    private string? _saveKey;
    private string? _savePayload;
    private bool _canEdit;
    private bool _fitOnRender;
    private bool _focusOnRender;
    private Task<IJSObjectReference>? _moduleTask;
    private ElementReference _viewport;
    private ElementReference _inspector;
    private ElementReference _overlay;
    private long _generation;

    [SupplyParameterFromQuery(Name = "from")] public string? From { get; set; }
    [SupplyParameterFromQuery(Name = "section")] public string? Section { get; set; }
    [SupplyParameterFromQuery(Name = "node")] public string? Node { get; set; }

    [Inject] internal ICameraAgentProcessingGraphUiService GraphService { get; set; } = default!;
    [Inject] internal NavigationManager NavigationManager { get; set; } = default!;
    [Inject] internal IJSRuntime JSRuntime { get; set; } = default!;
    [Inject] internal IServiceProvider Services { get; set; } = default!;

    internal static string NodeHref(string revisionId, string nodeId)
        => $"/operations/pipeline/graphs/new?from={Uri.EscapeDataString(revisionId)}&node={Uri.EscapeDataString(nodeId)}";

    protected override async Task OnParametersSetAsync()
    {
        _canEdit = await OperationsEdit.CanEditAsync(Services);
        var routeSource = string.IsNullOrWhiteSpace(From) ? null : From.Trim();
        var fromSection = routeSource is null && ProcessingNodeSectionRegistry.IsKnownSection(Section);
        if (!_loading && _draft is not null && _initialFrom == routeSource && _loadedFromSection == fromSection)
        {
            SelectDeepLink();
            return;
        }

        _loading = true;
        InvalidatePlan();
        var generation = _generation;
        var token = _lifetime.Token;
        try
        {
            var source = routeSource;
            if (fromSection)
            {
                var registry = await GraphService.GetRegistryAsync(token);
                if (generation != _generation || RedirectIfDenied(registry.Kind))
                    return;
                source = registry.Value?.ActiveRevisionId;
                if (source is null)
                {
                    _draft = null;
                    Message("The active graph could not be read. Open Named graphs to select a revision.", true);
                    return;
                }
            }
            BuilderDraft draft;
            IReadOnlyList<CaptureProcessingCatalogNode> catalog = [];
            if (source is null)
                draft = BuilderDraft.Start(GraphService.StepAliases);
            else
            {
                var result = await GraphService.GetRevisionDetailAsync(source, token);
                if (generation != _generation || RedirectIfDenied(result.Kind))
                    return;
                if (result.Value is not { } detail)
                {
                    _draft = null;
                    Message(result.Message ?? "The source revision could not be read.", true);
                    return;
                }
                draft = BuilderDraft.Open(detail.Pipeline, detail.State.Name, NextRevisionLabel(detail.State.Revision),
                    detail.State.RevisionId, detail.NodeVersions, GraphService.StepAliases);
                catalog = detail.Plan?.NodeCatalog ?? [];
            }
            var usage = await ReadAutomationUsageAsync(token);
            if (generation != _generation)
                return;
            _automationUsage = usage ?? new(null, []);
            _automationUsageUnavailable = usage is null;
            _loading = false;
            _initialFrom = routeSource;
            _loadedFromSection = fromSection;
            OpenDraft(draft);
            _catalog = catalog;
            SelectDeepLink();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (generation == _generation)
                _loading = false;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Automation usage is advisory and a failed read must leave the graph editor usable.")]
    private async ValueTask<CameraAgentAutomationGraphUsage?> ReadAutomationUsageAsync(CancellationToken cancellationToken)
    {
        if (Services.GetService<IScheduledProductPinProvider>() is not { } provider)
            return new CameraAgentAutomationGraphUsage(null, []);
        try
        {
            return await provider.ReadGraphUsageAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (Services.GetService<ILogger<ProcessingGraphEditorPage>>() is { } logger)
                LogAutomationUsageFailed(logger, exception.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(LogLevel.Warning, "Pipeline builder automation usage is unavailable ({FailureType}).")]
    private static partial void LogAutomationUsageFailed(ILogger logger, string failureType);

    private void OpenDraft(BuilderDraft draft)
    {
        _draft = draft;
        _undo.Clear();
        _redo.Clear();
        _editState = draft.Snapshot();
        _catalog = [];
        Select(null);
        _placing = null;
        _wireSource = null;
        EndDrag();
        _fitOnRender = true;
        InvalidatePlan();
    }

    private void SelectDeepLink()
    {
        if (_draft is not { } draft)
            return;
        _openSection = Section;
        if (!string.IsNullOrWhiteSpace(Node))
        {
            Select(draft.Find(Node));
            _missingSection = _selected is null ? $"Node '{Node}' was not found in this graph." : null;
        }
        else if (ProcessingNodeSectionRegistry.FindSection(Section) is { } entry)
        {
            Select(draft.Nodes.FirstOrDefault(node => ProcessingNodeSectionRegistry.MatchesSection(entry.Slug, node.Module.Alias)));
            _missingSection = _selected is null ? entry.MissingNodeMessage : null;
        }
        _focusOnRender = _selected is not null;
    }

    private void Select(BuilderNode? node)
    {
        _selected = node;
        _scheduledModule = null;
        _presentationSelected = false;
        _missingSection = null;
    }

    private void SelectPresentation()
    {
        Select(null);
        _presentationSelected = true;
    }

    private void ChooseModule(BuilderModule module)
    {
        _openSection = null;
        if (module.IsHost || module.Slot == BuilderSlot.Spine || BuilderModuleCatalog.IsSystem(module.Alias))
        {
            Select(_draft!.Nodes.FirstOrDefault(node => node.Module == module));
            if (_selected is null)
                Message(module.Scheduled ? "Configure this product in Automations." : "This built-in stage is supplied by centered profiles.", false);
            if (module.Scheduled)
                _scheduledModule = module;
            return;
        }
        if (module.Alias == BuilderModuleCatalog.Splitter)
        {
            _placing = module;
            return;
        }
        Place(module, module.Slot);
    }

    private BuilderModule? _scheduledModule;

    private void Place(BuilderModule module, BuilderSlot slot)
    {
        if (_busy)
            return;
        if (_draft!.Add(module, slot) is not { } node)
        {
            Message($"{module.Title} cannot be added to {BuilderModuleCatalog.SlotName(slot)}.", true);
            return;
        }
        Select(node);
        _placing = null;
        Changed();
    }

    private void StartDrag(BuilderModule module) => _draggedModule = module;
    private void StartDrag(BuilderNode node) => _draggedNode = node;
    private void EndDrag()
    {
        _draggedModule = null;
        _draggedNode = null;
    }

    private void Drop(BuilderSlot slot, int? cell = null)
    {
        if (_busy)
        {
            EndDrag();
            return;
        }
        if (cell is null && (_draggedModule ?? _placing) is { } module)
            Place(module, slot);
        else if (_draggedNode is { } node)
        {
            if (_draft!.Move(node, slot, cell))
                Changed();
            else
                Message($"{node.Module.Title} cannot be moved to {BuilderModuleCatalog.SlotName(slot)}.", true);
        }
        EndDrag();
    }

    private void SetWireSource(BuilderNode node)
    {
        _wireSource = _wireSource == node ? null : node;
        if (_wireSource is not null)
            Message($"Select an input port to connect {node.Id}.", false);
    }

    private void Wire(BuilderNode target)
    {
        if (_wireSource is not { } source)
            return;
        _wireSource = null;
        if (_draft!.Connect(source, target))
            Changed();
        else
            Message($"Cannot connect {source.Id} to {target.Id}. Check slot boundaries, locked connections and cycles.", true);
    }

    private void SetDependency(BuilderNode target, string input, bool present)
    {
        if (present && (_draft!.Find(input) is not { } source || !_draft.Connect(source, target)))
        {
            Message($"Cannot connect {input} to {target.Id}. Check slot boundaries, locked connections and cycles.", true);
            return;
        }
        if (!present)
            _draft!.Disconnect(target, input);
        Changed();
    }

    private static bool CanToggle(BuilderNode node)
        => !node.Locked || node.Row.OptionsDescriptor?.Find("enabled") is not null ||
            !node.Row.IsSystemManaged && !node.Row.Enabled && node.Module.Alias is "OverlayManifest" or "PresentationMaterializer";

    private async Task SetEnabledAsync(BuilderNode node, bool enabled)
    {
        if (!CanToggle(node) || node.Row.Enabled == enabled)
            return;
        node.Row.Enabled = enabled;
        _draft!.Update(node);
        Changed();
        await PreviewAsync();
    }

    private void Remove(BuilderNode node)
    {
        _draft!.Remove(node);
        Select(null);
        Changed();
    }

    private static readonly (string Label, string Color)[] Legend =
    [
        ("Raw frame", "#58a6ff"), ("Calibrated frame", "#39c5cf"), ("Combined (linear)", "#3fb950"),
        ("Preview image", "#e3b341"), ("Projected scene", "#bc8cff"), ("Cloud assessment", "#f778ba"),
        ("Presentation layer", "#ffa657"), ("Materialized image", "#e6edf3")
    ];

    private bool MatchesSearch(BuilderModule module)
        => module.Title.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase) ||
            module.Alias.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase);

    private IEnumerable<CameraAgentAutomationNodeUsage> UsagesFor(BuilderNode node)
        => node.Id == BuilderModuleCatalog.Raw || node.IsStillSourceKind
            ? _automationUsage.Usages.Where(usage => usage.NodeId == node.Id)
            : [];

    private string? StillSourceProblem(BuilderDraft draft, ScheduledStillSource binding)
    {
        var node = draft.Find(binding.Usage.NodeId);
        if (node is null || node.Id != binding.Usage.NodeId)
            return "is missing";
        if (!node.Row.Enabled)
            return "is disabled";
        if (!node.IsStillSourceKind || !draft.HasEnabledStillInput(node) ||
            _draftStillSources?.Any(source => ScheduledStillSource.Matches(binding.Preset, source)) == false)
            return "no longer produces the pinned still output";
        return null;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Draft still-source checks are advisory and a failed check must leave the graph editor usable.")]
    private async Task CheckDraftStillSourcesAsync(BuilderDraft draft)
    {
        var generation = _generation;
        if (_checkedSourceGeneration == generation || _automationUsage.StillSources.Count == 0 ||
            Services.GetService<IScheduledProductPinProvider>() is not { } provider)
            return;

        _checkedSourceGeneration = generation;
        var token = _lifetime.Token;
        try
        {
            if (!draft.TryCompile(out var pipeline, out _, requireAcknowledgement: false))
                return;

            var sources = await provider.ReadDraftSourcesAsync(pipeline, token);
            if (sources is not null && generation == _generation)
            {
                _draftStillSources = sources;
                if (_automationUsage.StillSources.Any(binding => StillSourceProblem(draft, binding) is not null))
                    StateHasChanged();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (Services.GetService<ILogger<ProcessingGraphEditorPage>>() is { } logger)
                LogDraftStillSourcesFailed(logger, exception.GetType().Name);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Pipeline builder draft still-source check failed ({FailureType}).")]
    private static partial void LogDraftStillSourcesFailed(ILogger logger, string failureType);

    private void SelectFromCanvas(BuilderNode node)
    {
        _openSection = null;
        Select(node);
        _focusOnRender = true;
    }

    private void SetOutputs(BuilderNode node, object? value)
    {
        if (int.TryParse(value?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count is >= 2 and <= 8 &&
            count >= _draft!.Nodes.Count(other => other.Row.DependsOn.Contains(node.Id)))
        {
            node.Outputs = count;
            Changed();
        }
        else
            Message("Choose 2–8 outputs and keep enough outputs for connected consumers.", true);
    }

    private void MoveNode(BuilderNode node, int delta)
    {
        if (_draft!.MoveRelative(node, delta))
            Changed();
    }

    private void AcknowledgeRepairs()
    {
        _draft!.Repairs.Clear();
        Changed();
    }

    private void AddAstrometryBranch()
    {
        BuilderNode? selected = null;
        foreach (var alias in new[] { "AstrometryPrediction", "MeasuredStellarAssociations", "MeasuredAstrometry" })
        {
            var module = _draft!.Palette.FirstOrDefault(item => item.Alias == alias);
            if (module is not null)
                selected = _draft.Nodes.FirstOrDefault(node => node.Module == module && node.Row.Enabled) ?? _draft.Add(module, module.Slot);
        }
        if (selected is not null)
        {
            SelectFromCanvas(selected);
            Changed();
        }
    }

    private void AutoLayout()
    {
        _draft!.AutoLayout();
        _fitOnRender = true;
        Changed();
    }

    private void Changed()
    {
        if (_editState is not null)
            _undo.Push(_editState);
        _editState = _draft!.Snapshot();
        _redo.Clear();
        InvalidatePlan();
    }

    private void InvalidatePlan()
    {
        _generation++;
        _busy = false;
        _plan = null;
        _validatedPipeline = null;
        _draftStillSources = null;
        _conflicts = [];
        _saved = null;
        _message = null;
        _isError = false;
        _validationRejected = false;
    }

    private void History(Stack<BuilderDraft.EditState> from, Stack<BuilderDraft.EditState> to)
    {
        if (!from.TryPop(out var state))
            return;
        to.Push(_editState!);
        var selectedId = _selected?.Id;
        _draft!.Restore(state);
        _editState = state;
        Select(_draft.Find(selectedId));
        _wireSource = null;
        InvalidatePlan();
    }

    private async Task PreviewAsync()
    {
        if (_draft is null || _loading || _busy)
            return;
        _conflicts = [];
        _plan = null;
        _validatedPipeline = null;
        if (!_draft.TryCompile(out var pipeline, out _))
        {
            _showDetails = true;
            return;
        }

        _busy = true;
        var generation = _generation;
        var token = _lifetime.Token;
        try
        {
            var preview = await GraphService.PreviewBuilderAsync(pipeline, _draft.SourceRevisionId, token);
            var result = preview.Result;
            if (generation != _generation || RedirectIfDenied(result.Kind))
                return;
            _conflicts = preview.Conflicts;
            _plan = result.Value;
            _validationRejected = _plan is null;
            if (_plan is not null)
            {
                _catalog = _plan.NodeCatalog;
                _validatedPipeline = pipeline;
            }
            Message(result.Message ?? (_plan is not null
                ? _draft.HasGraphChanges(pipeline) ? "The graph compiles." : "No graph changes. A new revision is unnecessary."
                : "The graph does not compile."), _plan is null);
            if (_plan is null)
                _showDetails = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (generation == _generation)
                _busy = false;
        }
    }

    private async Task SaveAsync()
    {
        if (_draft is not { } draft || _loading || _busy || _saved is not null)
            return;
        var generation = _generation;
        if (_validatedPipeline is null)
            await PreviewAsync();
        if (generation != _generation || _busy || _saved is not null ||
            _validatedPipeline is not { } pipeline || !draft.HasGraphChanges(pipeline))
            return;

        var payload = string.Join('\n', draft.Name.Trim(), draft.Revision.Trim(), draft.SourceRevisionId, _plan?.DesiredSha256, _plan?.EffectiveSha256);
        if (!string.Equals(_savePayload, payload, StringComparison.Ordinal))
        {
            _savePayload = payload;
            _saveKey = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        }

        _busy = true;
        var token = _lifetime.Token;
        try
        {
            var result = await GraphService.CreateRevisionAsync(draft.Name.Trim(), draft.Revision.Trim(), pipeline, _saveKey!,
                draft.SourceRevisionId is null ? "operator draft" : $"draft from {draft.SourceRevisionId}", draft.SourceRevisionId, token);
            if (generation != _generation || RedirectIfDenied(result.Kind))
                return;
            if (result.Kind != OperatorUiResultKind.Unavailable)
            {
                _saveKey = null;
                _savePayload = null;
            }
            _saved = result.Value;
            Message(result.Message ?? (_saved is not null ? "Saved as an immutable draft." : "The draft could not be saved."), _saved is null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (generation == _generation)
                _busy = false;
        }
    }

    private async Task ValidateAsync()
    {
        if (_loading || _busy)
            return;
        if (_saved is not { Lifecycle: ProcessingGraphRevisionLifecycle.Draft } saved)
        {
            await PreviewAsync();
            return;
        }
        _busy = true;
        var generation = _generation;
        var token = _lifetime.Token;
        try
        {
            var result = await GraphService.ValidateAsync(saved.RevisionId, Guid.NewGuid().ToString("N"), null, token);
            if (generation != _generation || RedirectIfDenied(result.Kind))
                return;
            _saved = result.Value ?? saved;
            Message(result.Message ?? (result.IsSuccess ? "The saved draft is validated." : "Validation failed."), !result.IsSuccess);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (generation == _generation)
                _busy = false;
        }
    }

    private async Task ImportAsync(InputFileChangeEventArgs args)
    {
        if (_loading || _busy)
            return;
        _busy = true;
        var generation = _generation;
        var token = _lifetime.Token;
        try
        {
            await using var stream = args.File.OpenReadStream(BuilderDraft.MaximumImportBytes, token);
            using var reader = new StreamReader(stream);
            var json = await reader.ReadToEndAsync(token);
            if (generation != _generation)
                return;
            var draft = BuilderDraft.Import(json, GraphService.StepAliases);
            OpenDraft(draft);
            Message("Graph JSON imported.", false);
        }
        catch (Exception exception) when (exception is IOException or JsonException or NotSupportedException)
        {
            if (generation == _generation)
                Message("Import failed. Choose a supported pipeline JSON file of at most 1 MiB.", true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (generation == _generation)
                _busy = false;
        }
    }

    private async Task ExportAsync()
    {
        if (_draft!.TryCompile(out var pipeline, out _, requireAcknowledgement: false))
            await InvokeModuleAsync("download", _draft.Export(pipeline));
        else
            _showDetails = true;
    }

    private string? EdgePolicy(BuilderNode node, string input)
        => _catalog.FirstOrDefault(entry => string.Equals(entry.Id, node.Id, StringComparison.OrdinalIgnoreCase))?.Dependencies
            .FirstOrDefault(edge => string.Equals(edge.ProducerId, input, StringComparison.OrdinalIgnoreCase)) is { } policy
            ? policy.Required ? "required" : "optional" : null;

    private bool RedirectIfDenied(OperatorUiResultKind kind)
    {
        if (kind != OperatorUiResultKind.Unauthorized)
            return false;
        NavigationManager.NavigateTo("/Account/AccessDenied");
        return true;
    }

    private void Message(string text, bool error)
    {
        _message = text;
        _isError = error;
    }

    private Task<IJSObjectReference> GetModuleAsync(CancellationToken token)
        => _moduleTask ??= JSRuntime.InvokeAsync<IJSObjectReference>("import", token, "./Components/Pages/ProcessingGraphEditorPage.razor.js").AsTask();

    private async Task InvokeModuleAsync(string identifier, params object?[] args)
    {
        try
        {
            var token = _lifetime.Token;
            token.ThrowIfCancellationRequested();
            var module = await GetModuleAsync(token);
            token.ThrowIfCancellationRequested();
            await module.InvokeVoidAsync(identifier, token, args);
        }
        catch (JSException exception)
        {
            if (Services.GetService<ILogger<ProcessingGraphEditorPage>>() is { } logger)
                LogModuleInteropFailed(logger, identifier, exception);
        }
        catch (Exception exception) when (exception is JSDisconnectedException or ObjectDisposedException ||
            exception is OperationCanceledException && _lifetime.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(LogLevel.Warning, "Pipeline builder JavaScript interop call '{Identifier}' failed.")]
    private static partial void LogModuleInteropFailed(ILogger logger, string identifier, Exception exception);

    private Task ZoomAsync(int direction) => InvokeModuleAsync("zoom", _viewport, direction);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_canEdit || _draft is not { } draft || _loading)
            return;
        if (_fitOnRender)
        {
            _fitOnRender = false;
            await ZoomAsync(0);
        }
        if (_focusOnRender)
        {
            _focusOnRender = false;
            await InvokeModuleAsync("focusInspector", _inspector);
        }
        if (_selected is { } node && BuilderOverlayPreview.For(node) is { } preview)
            await InvokeModuleAsync("drawOverlay", _overlay, preview);
        if (ReferenceEquals(_draft, draft) && !_loading)
            await CheckDraftStillSourcesAsync(draft);
    }

    internal static string NextRevisionLabel(string current)
        => int.TryParse(current, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number < int.MaxValue
            ? (number + 1).ToString(CultureInfo.InvariantCulture) : $"{current}-next";

    public async ValueTask DisposeAsync()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        _generation++;
        try
        {
            await _lifetime.CancelAsync();
            if (_moduleTask is not null && !_moduleTask.IsFaulted && !_moduleTask.IsCanceled)
                await (await _moduleTask).DisposeAsync();
        }
        catch (Exception exception) when (exception is JSException or JSDisconnectedException or ObjectDisposedException ||
            exception is OperationCanceledException && _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            _lifetime.Dispose();
        }
    }
}
