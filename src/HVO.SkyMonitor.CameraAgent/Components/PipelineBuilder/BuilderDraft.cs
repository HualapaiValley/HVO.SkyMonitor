using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Deployment.Contracts;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;

internal sealed class BuilderNode(BuilderModule module, ProcessingGraphDraftModel.NodeRow row, BuilderSlot slot, int cell, bool locked = false)
{
    public BuilderModule Module { get; } = module;
    public ProcessingGraphDraftModel.NodeRow Row { get; } = row;
    public string Id => Row.Id;
    public BuilderSlot Slot { get; set; } = slot;
    public int Cell { get; set; } = cell;
    public bool Locked { get; } = locked;
    public bool IsSplitter => Module.Alias == BuilderModuleCatalog.Splitter;
    public bool IsGraphStep => !Module.IsHost && !IsSplitter && Id != BuilderModuleCatalog.Raw && !DisplayOnly;
    public bool IsStillSourceKind => Module.Alias is "Preview" or "CalibratedPreview" or "CombinedPreview";
    public bool DisplayOnly { get; init; }
    public int Outputs { get; set; } = 3;
}

internal sealed record BuilderLayoutNode(string Id, BuilderSlot Slot, int Cell);
internal sealed record BuilderSplitter(string Id, BuilderSlot Slot, int Cell, string? Input, int Outputs, IReadOnlyList<string> Consumers);
internal sealed record BuilderLayout(IReadOnlyList<BuilderLayoutNode> Nodes, IReadOnlyList<BuilderSplitter> Splitters);
internal sealed record BuilderDocument(string Name, string Revision, CapturePipelineConfig Pipeline,
    [property: JsonPropertyName("x-builderLayout")] BuilderLayout? Layout);
internal sealed record BuilderProblem(string Message, string? NodeId = null);

internal sealed class BuilderDraft
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter<CaptureProcessingPersistenceMode>(allowIntegerValues: false),
            new JsonStringEnumConverter<BuilderSlot>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
        }
    };
    private static readonly Lazy<CapturePipelineConfig> InstallerPipeline = new(ReadInstallerPipeline);
    private const int MaximumCell = 255;
    internal const int MaximumImportBytes = 1024 * 1024;
    internal static string InstallerPipelineVersion => CameraConfigurationDefaultsVersion.LatestId;
    private readonly ProcessingGraphDraftModel _rows;
    private readonly CapturePipelineConfig _loadedPipeline;
    private readonly HashSet<string> _registered;
    private readonly Dictionary<string, (BuilderSlot Slot, int Cell)> _loadedPositions = new(StringComparer.OrdinalIgnoreCase);

    private BuilderDraft(CapturePipelineConfig pipeline, string name, string revision, string? source,
        ProcessingGraphNodeVersions? versions, IEnumerable<string> registered, BuilderLayout? layout)
    {
        _loadedPipeline = pipeline;
        _registered = registered.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _rows = ProcessingGraphDraftModel.FromPipeline(pipeline, source, name, revision, versions);
        var ignored = _rows.Nodes.Where(row => BuilderModuleCatalog.Find(row.Type) is not { IsHost: false } module ||
            !_registered.Contains(module.Alias) && !BuilderModuleCatalog.IsSystem(module.Alias)).ToArray();
        foreach (var row in ignored)
        {
            Notices.Add($"Ignored unsupported module '{row.Type}' ({row.Id}).");
            _rows.Nodes.Remove(row);
            if (!_rows.Nodes.Any(other => string.Equals(other.Id, row.Id, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var other in _rows.Nodes)
                    other.DependsOn.RemoveWhere(id => string.Equals(id, row.Id, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (pipeline.SchemaVersion == CapturePipelineSchemaVersions.LegacyV1)
        {
            foreach (var row in _rows.Nodes)
            {
                if (row.OptionsDescriptor?.Find("enabled") is not null && row.OptionsForm?.Get("enabled") == bool.FalseString)
                    row.Enabled = false;
            }
        }

        RestoreSpine();
        var spine = BuilderModuleCatalog.Spine;
        Nodes.Add(new(BuilderModuleCatalog.Find(BuilderModuleCatalog.Raw)!, new() { Id = BuilderModuleCatalog.Raw }, BuilderSlot.Spine, 0, true));
        for (var column = 1; column < spine.Count; column++)
        {
            var fixedStep = spine[column];
            var row = FindSpine(fixedStep)!;
            Nodes.Add(new(BuilderModuleCatalog.Find(row.Type)!, row, BuilderSlot.Spine, column, true));
        }
        foreach (var row in _rows.Nodes.OrderBy(static row => row.SourceStep?.Order ?? int.MaxValue).ThenBy(static row => row.Id, StringComparer.Ordinal))
        {
            if (Nodes.Any(node => ReferenceEquals(node.Row, row)))
                continue;

            var module = BuilderModuleCatalog.Find(row.Type)!;
            var slot = InitialSlot(row);
            if (module.Alias == "RollingCombination" && slot == BuilderSlot.Pre)
                module = module with { Slot = BuilderSlot.Pre };
            Nodes.Add(new(module, row, slot, NextCell(slot), BuilderModuleCatalog.IsSystem(module.Alias)));
        }
        foreach (var module in BuilderModuleCatalog.Modules.Where(static module => module.IsHost && !module.Scheduled))
            Nodes.Add(new(module, new() { Id = module.Alias }, BuilderSlot.Host, NextCell(BuilderSlot.Host), true));
        RefreshCenteredPrediction();
        if (layout is not null)
            ApplyLayout(layout);
        foreach (var node in Nodes.Where(static node => node.Row.SourceStep is not null))
            _loadedPositions.TryAdd(node.Id, (node.Slot, node.Cell));
    }

    public List<BuilderNode> Nodes { get; } = [];
    public List<string> Notices { get; } = [];
    public List<BuilderProblem> Repairs { get; } = [];
    public string Name { get => _rows.Name; set => _rows.Name = value; }
    public string Revision { get => _rows.Revision; set => _rows.Revision = value; }
    public string? SourceRevisionId => _rows.SourceRevisionId;
    public IEnumerable<BuilderModule> Palette => BuilderModuleCatalog.Modules.Where(module => _registered.Contains(module.Alias) ||
        module.IsHost || BuilderModuleCatalog.IsSystem(module.Alias) || module.Alias is BuilderModuleCatalog.Raw or BuilderModuleCatalog.Splitter);

    public static BuilderDraft Start(IEnumerable<string> registered)
        => Open(InstallerPipeline.Value, "installer-defaults", "draft-1", null, null, registered);

    public static BuilderDraft Open(CapturePipelineConfig pipeline, string name, string revision, string? source,
        ProcessingGraphNodeVersions? versions, IEnumerable<string> registered)
        => new(pipeline, name, revision, source, versions, registered, null);

    public static BuilderDraft Import(string json, IEnumerable<string> registered)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("A graph JSON object is required.");
        var wrapped = root.TryGetProperty("pipeline", out var pipelineElement);
        var pipeline = (wrapped ? pipelineElement : root).Deserialize<CapturePipelineConfig>(Json)
            ?? throw new JsonException("A pipeline definition is required.");
        if (pipeline.Steps is null || pipeline.Steps.Count >= ProcessingGraphCompiler.MaximumNodes ||
            pipeline.Steps.Any(static step => step is null || string.IsNullOrWhiteSpace(step.Type) ||
                step.DependsOn is { Count: >= ProcessingGraphCompiler.MaximumNodes } || step.DependsOn?.Any(string.IsNullOrWhiteSpace) == true))
            throw new JsonException("The graph has too many steps or malformed inputs.");

        string ReadLabel(string key, string fallback) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : fallback;

        var layout = root.TryGetProperty("x-builderLayout", out var metadata) ? ReadLayout(metadata) : null;
        return new(pipeline, ReadLabel("name", "imported-graph"), ReadLabel("revision", "draft-1"), null, null, registered, layout);
    }

    private static BuilderLayout? ReadLayout(JsonElement metadata)
    {
        if (metadata.ValueKind != JsonValueKind.Object)
            return null;
        if (metadata.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            return metadata.Deserialize<BuilderLayout>(Json);
        // The prototype used a map keyed by node ID with slot and rank values.
        var placements = new List<BuilderLayoutNode>();
        foreach (var entry in metadata.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object ||
                !entry.Value.TryGetProperty("slot", out var slot) || slot.ValueKind != JsonValueKind.String ||
                !entry.Value.TryGetProperty("rank", out var rank) || rank.ValueKind != JsonValueKind.Number || !rank.TryGetInt32(out var cell))
                continue;
            var placement = slot.GetString() switch
            {
                "pre" => BuilderSlot.Pre,
                "layers" => BuilderSlot.Presentation,
                "analysis" => BuilderSlot.Analysis,
                "post" => BuilderSlot.Post,
                "outputs" => BuilderSlot.Outputs,
                _ => BuilderSlot.Spine
            };
            if (placement != BuilderSlot.Spine)
                placements.Add(new(entry.Name, placement, cell));
        }
        return new(placements, []);
    }

    public string Export(CapturePipelineConfig pipeline) => JsonSerializer.Serialize(new BuilderDocument(Name, Revision, pipeline, new(
        Nodes.Where(static node => !node.Locked && !node.IsSplitter).Select(static node => new BuilderLayoutNode(node.Id, node.Slot, node.Cell)).ToArray(),
        Nodes.Where(static node => node.IsSplitter).Select(node => new BuilderSplitter(node.Id, node.Slot, node.Cell, node.Row.DependsOn.FirstOrDefault(),
            node.Outputs, Nodes.Where(other => other.Row.DependsOn.Contains(node.Id)).Select(static other => other.Id).ToArray())).ToArray())), Json);

    internal sealed record EditNode(BuilderModule Module, ProcessingGraphDraftModel.NodeRow Original, BuilderSlot Slot, int Cell,
        bool Locked, bool DisplayOnly, int Outputs, bool Enabled, bool Required, CaptureProcessingPublicationPolicy? Publication,
        string[] Dependencies, JsonElement? Options, Dictionary<string, string>? InvalidInputs);
    internal sealed record EditState(string Name, string Revision, EditNode[] Nodes, BuilderProblem[] Repairs, string[] StepOrder);

    public EditState Snapshot() => new(Name, Revision, Nodes.Select(static node =>
    {
        var form = node.Row.OptionsForm;
        var invalid = form is { HasEdits: true, Diagnostics.Count: > 0 }
            ? form.Descriptor.Options.Where(static option => option.Kind is not (ProcessingOptionKind.RowCollection or
                ProcessingOptionKind.ChoiceCollection or ProcessingOptionKind.EnumCollection or ProcessingOptionKind.TextCollection))
                .ToDictionary(static option => option.Key, option => form.Get(option.Key), StringComparer.Ordinal)
            : null;
        return new EditNode(node.Module, node.Row, node.Slot, node.Cell, node.Locked, node.DisplayOnly, node.Outputs,
            node.Row.Enabled, node.Row.Required, node.Row.Publication, node.Row.DependsOn.ToArray(), node.Row.BuildOptions(), invalid);
    }).ToArray(), Repairs.ToArray(), _rows.Nodes.Select(static row => row.Id).ToArray());

    public void Restore(EditState state)
    {
        var stepPositions = state.StepOrder.Select((id, index) => (id, index))
            .ToLookup(static entry => entry.id, static entry => entry.index, StringComparer.OrdinalIgnoreCase);
        Name = state.Name;
        Revision = state.Revision;
        Repairs.Clear();
        Repairs.AddRange(state.Repairs);
        Nodes.Clear();
        foreach (var entry in state.Nodes)
        {
            var row = new ProcessingGraphDraftModel.NodeRow
            {
                Id = entry.Original.Id,
                Type = entry.Original.Type,
                Enabled = entry.Enabled,
                Required = entry.Required,
                Publication = entry.Publication,
                DependsOn = new(entry.Dependencies, StringComparer.OrdinalIgnoreCase),
                Options = entry.Options,
                SourceStep = entry.Original.SourceStep,
                SourceVersions = entry.Original.SourceVersions,
                SystemManagedStep = entry.Original.SystemManagedStep,
                IsRetainedFromSource = entry.Original.IsRetainedFromSource
            };
            if (entry.InvalidInputs is not null && row.OptionsForm is { } form)
            {
                foreach (var (key, value) in entry.InvalidInputs)
                    form.Set(key, value);
            }
            Nodes.Add(new(entry.Module, row, entry.Slot, entry.Cell, entry.Locked) { DisplayOnly = entry.DisplayOnly, Outputs = entry.Outputs });
        }
        _rows.Nodes.Clear();
        _rows.Nodes.AddRange(Nodes.Where(static node => node.IsGraphStep)
            .OrderBy(node => stepPositions[node.Id].DefaultIfEmpty(int.MaxValue).First()).Select(static node => node.Row));
    }

    public BuilderNode? Find(string? id) => Nodes.Find(node => string.Equals(node.Id, id, StringComparison.OrdinalIgnoreCase));

    public bool HasEnabledStillInput(BuilderNode node)
    {
        var inputs = node.Row.DependsOn.SelectMany(input => Resolve(input, [])).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return inputs is [var input] && Find(input) is { Row.Enabled: true };
    }

    public BuilderNode? Add(BuilderModule module, BuilderSlot slot)
    {
        if (!BuilderModuleCatalog.Accepts(slot, module) || slot is BuilderSlot.Spine or BuilderSlot.Host ||
            BuilderModuleCatalog.IsSystem(module.Alias) || NextCell(slot) > MaximumCell ||
            Nodes.Count(static node => !node.Module.IsHost) >= ProcessingGraphCompiler.MaximumNodes)
            return null;

        var id = module.Alias;
        for (var suffix = 2; Find(id) is not null; suffix++)
            id = string.Create(CultureInfo.InvariantCulture, $"{module.Alias}-{suffix}");

        var inputs = module.Inputs.Select(input => Find(input) ??
            Nodes.FirstOrDefault(other => other.Module.Alias == input && other.Row.Enabled))
            .OfType<BuilderNode>().Select(static node => node.Id);
        // A named Preview such as NightlyPreview carries its own product variant and publication policy.
        var prototype = InstallerPipeline.Value.Steps.FirstOrDefault(step => step.Type == module.Alias &&
            (module.Alias != "Preview" || step.Id == module.Alias));
        var row = new ProcessingGraphDraftModel.NodeRow
        {
            Id = id,
            Type = module.Alias,
            Required = false,
            DependsOn = new HashSet<string>(inputs, StringComparer.OrdinalIgnoreCase),
            Options = prototype?.Options,
            Publication = prototype?.Publication ?? (slot == BuilderSlot.Presentation
                ? new(CaptureProcessingPersistenceMode.DurableLocal) : null)
        };
        var node = new BuilderNode(module, row, slot, NextCell(slot));
        Nodes.Add(node);
        if (node.IsGraphStep)
            _rows.Nodes.Add(row);
        if (slot == BuilderSlot.Presentation && !node.IsSplitter)
        {
            foreach (var consumer in Nodes.Where(static other => other.Slot == BuilderSlot.Spine &&
                         other.Module.Alias is "OverlayManifest" or "PresentationMaterializer"))
                consumer.Row.DependsOn.Add(id);
        }
        Update(node);
        return node;
    }

    public void Update(BuilderNode node)
    {
        _rows.EnsureRegionalVisibilityWiring(node.Row);
        foreach (var other in Nodes.Where(static node => node.Module.Alias == BuilderModuleCatalog.Prediction).ToArray())
        {
            if (!_rows.Nodes.Contains(other.Row))
                Nodes.Remove(other);
        }
        RefreshCenteredPrediction();
    }

    public void Remove(BuilderNode node)
    {
        if (node.Locked)
            return;
        if (node.IsSplitter && node.Row.DependsOn.FirstOrDefault() is { } input)
        {
            foreach (var consumer in Nodes.Where(other => other.Row.DependsOn.Remove(node.Id)))
                consumer.Row.DependsOn.Add(input);
        }
        else
        {
            foreach (var other in Nodes)
                other.Row.DependsOn.Remove(node.Id);
        }
        _rows.Remove(node.Row);
        Nodes.Remove(node);
        Update(node);
    }

    public bool Move(BuilderNode node, BuilderSlot slot, int? cell = null)
    {
        if (node.Locked || !BuilderModuleCatalog.Accepts(slot, node.Module))
            return false;
        var target = cell ?? NextCell(slot);
        if (target is < 0 or > MaximumCell)
            return false;
        // Inserting on an occupied cell shifts the following nodes to the right.
        var displaced = Nodes.Where(other => other != node && other.Slot == slot && other.Cell >= target)
            .OrderBy(static other => other.Cell).ToArray();
        var next = target + 1;
        foreach (var other in displaced)
        {
            if (other.Cell >= next)
                break;
            if (other.Locked || next > MaximumCell)
                return false;
            next++;
        }
        next = target + 1;
        foreach (var other in displaced)
        {
            if (other.Cell >= next)
                break;
            other.Cell = next++;
        }
        node.Slot = slot;
        node.Cell = target;
        return true;
    }

    public bool MoveRelative(BuilderNode node, int direction)
    {
        var other = Nodes.Where(other => other.Slot == node.Slot && (long)(other.Cell - node.Cell) * direction > 0)
            .OrderBy(other => Math.Abs(other.Cell - node.Cell)).FirstOrDefault();
        if (node.Locked || other is null || other.Locked)
            return false;
        (node.Cell, other.Cell) = (other.Cell, node.Cell);
        return true;
    }

    public void AutoLayout()
    {
        foreach (var slot in Enum.GetValues<BuilderSlot>().Where(static slot => slot != BuilderSlot.Spine))
        {
            var index = 0;
            foreach (var node in Nodes.Where(node => node.Slot == slot).OrderBy(static node => node.Cell))
                node.Cell = index++;
        }
    }

    public bool Connect(BuilderNode source, BuilderNode target)
    {
        if (source == target || target.Row.DependsOn.Contains(source.Id) ||
            source.Module.IsHost || target.Module.IsHost || target.DisplayOnly ||
            target.Row.IsSystemManaged || target.Id == BuilderModuleCatalog.Raw ||
            (source.Locked && target.Locked) || Reaches(source, target, []))
            return false;
        if (target.IsSplitter && target.Row.DependsOn.Count > 0 ||
            source.IsSplitter && Nodes.Count(node => node.Row.DependsOn.Contains(source.Id)) >= source.Outputs)
            return false;
        if (source.Slot == BuilderSlot.Presentation && target.Slot != BuilderSlot.Presentation &&
            target.Module.Alias is not ("OverlayManifest" or "PresentationMaterializer") && !target.IsSplitter)
            return false;
        if (source.IsSplitter && Resolve(source.Id, []).SingleOrDefault() is { } producer && target.Row.DependsOn.Contains(producer))
        {
            if (IsLockedEdge(target, producer))
                return false;
            target.Row.DependsOn.Remove(producer);
        }
        if (source.DisplayOnly && source.Module.Alias == BuilderModuleCatalog.Prediction)
        {
            _rows.Nodes.Add(source.Row);
            Nodes.Remove(source);
            RefreshCenteredPrediction();
        }
        return target.Row.DependsOn.Add(source.Id);
    }

    public bool IsLockedEdge(BuilderNode target, string input)
        => target.Row.IsSystemManaged || target.Locked && Find(input) is { Locked: true };

    public void Disconnect(BuilderNode target, string input)
    {
        if (!IsLockedEdge(target, input))
            target.Row.DependsOn.Remove(input);
    }

    public bool HasGraphChanges(CapturePipelineConfig pipeline)
        => SourceRevisionId is null || JsonSerializer.Serialize(_loadedPipeline, Json) != JsonSerializer.Serialize(pipeline, Json);

    public bool TryCompile(out CapturePipelineConfig pipeline, out IReadOnlyList<BuilderProblem> problems, bool requireAcknowledgement = true)
    {
        var errors = requireAcknowledgement ? new List<BuilderProblem>(Repairs) : [];
        if (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Revision))
            errors.Add(new("Enter a graph name and revision label."));
        foreach (var duplicate in Nodes.Where(static node => !node.Module.IsHost).GroupBy(static node => node.Id, StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1))
            errors.Add(new($"Node identifier '{duplicate.Key}' is used more than once.", duplicate.Key));
        foreach (var duplicate in Nodes.Where(static node => node.Module.Slot == BuilderSlot.Spine && node.Slot != BuilderSlot.Spine))
            errors.Add(new($"Required module '{duplicate.Module.Alias}' is present more times than the spine allows.", duplicate.Id));
        foreach (var overlap in Nodes.Where(static node => node.Slot == BuilderSlot.Presentation).GroupBy(static node => node.Cell).Where(static group => group.Count() > 1))
            errors.Add(new($"Presentation layers overlap in cell {overlap.Key + 1}: {string.Join(", ", overlap.Select(static node => node.Id))}. Move a layer or use Auto-layout."));
        foreach (var node in Nodes.Where(static node => node.IsGraphStep || node.IsSplitter))
        {
            if (node.Row.DependsOn.Count == 0)
                errors.Add(new($"{node.Id} needs an input.", node.Id));
            foreach (var input in node.Row.DependsOn)
            {
                if (Find(input) is not { Module.IsHost: false } producer)
                    errors.Add(new($"{node.Id} depends on missing input '{input}'.", node.Id));
                else if (Reaches(producer, node, []))
                    errors.Add(new($"{node.Id} depends on itself through '{input}'.", node.Id));
            }
            if (node.IsSplitter && node.Row.DependsOn.Count != 1)
                errors.Add(new($"{node.Id} must have one input.", node.Id));
            if (node.Row.OptionsForm is { HasEdits: true } form && !form.TryBuild(out _, out var diagnostics))
                errors.AddRange(diagnostics.Select(diagnostic => new BuilderProblem($"{node.Id} {diagnostic.Path}: {diagnostic.Message}", node.Id)));
            if (node.Row is { HasOptionEdits: false, Options: { } retained, OptionsDescriptor: { } descriptor })
            {
                var decoded = ProcessingNodeOptionsCodec.Decode(descriptor, retained, ProcessingNodeOptionsCodec.DefaultPath,
                    allowQuotedNumbers: node.Row.IsRetainedFromSource);
                errors.AddRange(decoded.Diagnostics.Select(diagnostic => new BuilderProblem($"{node.Id} {diagnostic.Path}: {diagnostic.Message}", node.Id)));
            }
            foreach (var expected in node.Module.Inputs)
            {
                // The compiler checks artifact roles for modules whose default producer is interchangeable.
                if (node.Row.SourceStep is not null || node.Locked || expected == BuilderModuleCatalog.Raw ||
                    node.Module.Alias is "JpegEncoding" or "WeatherCloudOverlay" or "Storage")
                    continue;
                if (!node.Row.DependsOn.SelectMany(input => Resolve(input, [])).Any(id => Find(id)?.Module.Alias ==
                    (BuilderModuleCatalog.Find(expected)?.Alias ?? expected)))
                    errors.Add(new($"{node.Id} needs an input from {expected}.", node.Id));
            }
        }

        problems = errors.Distinct().ToArray();
        if (problems.Count > 0)
        {
            pipeline = CapturePipelineConfig.Empty;
            return false;
        }
        var graphNodes = Nodes.Where(static node => node.IsGraphStep).ToArray();
        var reorderedSlots = graphNodes.Where(node => !node.Locked && node.Row.SourceStep is not null &&
                _loadedPositions.TryGetValue(node.Id, out var loaded) && loaded != (node.Slot, node.Cell))
            .Select(static node => node.Slot).ToHashSet();
        // Preserve stored step order and omitted fields on unmodified revisions.
        var byRow = graphNodes.ToDictionary(static node => node.Row);
        var ordered = _rows.Nodes.Select(row => byRow[row]);
        pipeline = new(ordered.Select(node => BuildStep(node, reorderedSlots.Contains(node.Slot))).ToArray(), CapturePipelineSchemaVersions.ExplicitV2,
            CapturePipelineDependencyPolicy.RejectEnabledHardDependent);
        return true;
    }

    private CaptureProcessingStepConfig BuildStep(BuilderNode node, bool reorderedSlot)
    {
        var row = node.Row;
        if (row.SystemManagedStep is { } managed)
            return managed;
        var original = row.SourceStep;
        var resolved = row.DependsOn.SelectMany(input => Resolve(input, [])).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var order = original?.Order;
        if (original is null || reorderedSlot && !node.Locked)
            order = SlotOrder(node.Slot) + node.Cell;

        var options = StripLegacyEnabled(row.BuildOptions());
        if (original is not null && row.DependsOn.SetEquals(original.DependsOn ?? []) && row.DependsOn.SetEquals(resolved))
            return original with { Order = order, Enabled = row.Enabled == (original.Enabled ?? true) ? original.Enabled : row.Enabled, Options = options };

        if (original is null && node.Module.Alias == "JpegEncoding" &&
            resolved is [var producer] && Find(producer)?.Module.Alias is "Preview" or "CalibratedPreview" or "CombinedPreview")
        {
            var jpegOptions = options is { } value ? JsonObject.Create(value)! : new JsonObject();
            jpegOptions["sourceRole"] = nameof(FrameArtifactRole.Preview);
            options = JsonSerializer.SerializeToElement(jpegOptions, Json);
        }
        return new(node.Module.Alias, node.Id, order, options, resolved, row.Required, row.Enabled ? null : false, row.Publication);
    }

    private static JsonElement? StripLegacyEnabled(JsonElement? options)
    {
        if (options is not { ValueKind: JsonValueKind.Object } value ||
            !value.EnumerateObject().Any(static property => string.Equals(property.Name, "enabled", StringComparison.OrdinalIgnoreCase)))
            return options;

        var buffer = new ArrayBufferWriter<byte>();
        var remaining = 0;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject())
            {
                if (string.Equals(property.Name, "enabled", StringComparison.OrdinalIgnoreCase))
                    continue;
                property.WriteTo(writer);
                remaining++;
            }
            writer.WriteEndObject();
        }
        if (remaining == 0)
            return null;
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static BuilderSlot InitialSlot(ProcessingGraphDraftModel.NodeRow row)
    {
        var module = BuilderModuleCatalog.Find(row.Type)!;
        if (module.Alias == "RollingCombination" &&
            row.OptionsDescriptor?.DescriptorId == RollingCombinationOptionDescriptors.MixedGain.DescriptorId)
            return BuilderSlot.Pre;
        // Keep invalid duplicates removable without assigning them a position on the fixed spine.
        return module.Slot == BuilderSlot.Spine ? BuilderSlot.Analysis : module.Slot;
    }

    private static int SlotOrder(BuilderSlot slot) => slot switch
    {
        BuilderSlot.Pre => 0,
        BuilderSlot.Analysis => 250,
        BuilderSlot.Presentation => 500,
        BuilderSlot.Post => 750,
        BuilderSlot.Outputs => 1100,
        _ => 1500
    };

    private string[] Resolve(string input, HashSet<string> visited)
    {
        if (Find(input) is not { IsSplitter: true } splitter)
            return [input];
        if (!visited.Add(input))
            return [];
        return splitter.Row.DependsOn.SelectMany(id => Resolve(id, visited)).ToArray();
    }

    private bool Reaches(BuilderNode from, BuilderNode to, HashSet<BuilderNode> visited)
        => from == to || visited.Add(from) && from.Row.DependsOn.Any(id => Find(id) is { } producer && Reaches(producer, to, visited));

    private int NextCell(BuilderSlot slot) => Nodes.Where(node => node.Slot == slot).Select(static node => node.Cell).DefaultIfEmpty(-1).Max() + 1;

    private void RestoreSpine()
    {
        foreach (var fixedNode in BuilderModuleCatalog.Spine.Skip(1))
        {
            if (FindSpine(fixedNode) is not null)
                continue;
            var template = InstallerPipeline.Value.Steps.Single(step => step.Id == fixedNode.Id);
            var restored = ProcessingGraphDraftModel.FromPipeline(InstallerPipeline.Value with { Steps = [template] }, null, "", "").Nodes[0];
            var selectedIds = BuilderModuleCatalog.Spine.Skip(1).ToDictionary(static step => step.Id,
                step => FindSpine(step)?.Id ?? step.Id, StringComparer.OrdinalIgnoreCase);
            var available = _rows.Nodes.Select(static row => row.Id).Concat(selectedIds.Values).Append(BuilderModuleCatalog.Raw).ToHashSet(StringComparer.OrdinalIgnoreCase);
            restored.DependsOn = restored.DependsOn.Select(input => selectedIds.GetValueOrDefault(input, input))
                .Where(available.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (SourceRevisionId is not null && (fixedNode.Alias == "Storage" ||
                fixedNode.Alias is "OverlayManifest" or "PresentationMaterializer" && !HasPresentationInputs()))
            {
                // A retained profile may have no publication or presentation branch.
                // Restore the locked position without enabling processing that has no configured inputs.
                restored.Enabled = false;
                foreach (var existing in _rows.Nodes)
                    existing.DependsOn.RemoveWhere(input => string.Equals(input, fixedNode.Id, StringComparison.OrdinalIgnoreCase));
            }
            restored.DependsOn.RemoveWhere(input => _rows.Nodes.Any(row => !row.Enabled &&
                string.Equals(row.Id, input, StringComparison.OrdinalIgnoreCase)));
            if (restored.DependsOn.Count == 0)
                restored.DependsOn.UnionWith(BuilderModuleCatalog.Find(fixedNode.Alias)!.Inputs
                    .Select(input => selectedIds.GetValueOrDefault(input, input)).Where(input => available.Contains(input) &&
                        !_rows.Nodes.Any(row => !row.Enabled && string.Equals(row.Id, input, StringComparison.OrdinalIgnoreCase))));
            if (restored.DependsOn.Count == 0)
                restored.DependsOn.Add(BuilderModuleCatalog.Raw);
            _rows.Nodes.Add(restored);
            var status = restored.Enabled ? "Check its settings." : "It is disabled because this revision has no compatible inputs or publication settings.";
            Repairs.Add(new($"Required spine node {fixedNode.Id} was missing and has been restored. {status}", fixedNode.Id));
        }
    }

    private bool HasPresentationInputs()
        => _rows.Nodes.Any(static row => row.Enabled && string.Equals(row.Type, "SceneStylePresentationLayerV1", StringComparison.OrdinalIgnoreCase)) &&
            _rows.Nodes.Any(static row => row.Enabled && string.Equals(row.Type, "FrameFactsPresentationLayerV1", StringComparison.OrdinalIgnoreCase));

    private void RefreshCenteredPrediction()
    {
        if (!_rows.IsCenteredGraph || Nodes.Any(static node => node.Module.Alias == BuilderModuleCatalog.Prediction))
            return;

        const string prediction = BuilderModuleCatalog.Prediction;
        var existing = _rows.Nodes.Find(static row => row.Type == prediction);
        var step = new CaptureProcessingStepConfig(prediction, prediction, DependsOn: [BuilderModuleCatalog.Raw], Required: false,
            Publication: new(CaptureProcessingPersistenceMode.DurableLocal));
        var row = existing ?? new() { Id = prediction, Type = prediction, Required = false, DependsOn = [BuilderModuleCatalog.Raw], SystemManagedStep = step };
        var displayOnly = existing is null && !_rows.Nodes.Any(node => node.Enabled && node.DependsOn.Contains(prediction));
        if (existing is null && !displayOnly)
            _rows.Nodes.Add(row);
        Nodes.Add(new(BuilderModuleCatalog.Find(prediction)!, row, BuilderSlot.Analysis, NextCell(BuilderSlot.Analysis), true) { DisplayOnly = displayOnly });
    }

    private void ApplyLayout(BuilderLayout layout)
    {
        foreach (var entry in layout.Nodes ?? [])
        {
            if (entry is not null && Find(entry.Id) is { Locked: false } node && ValidPosition(entry.Slot, entry.Cell, node.Module))
            {
                node.Slot = entry.Slot;
                node.Cell = entry.Cell;
            }
        }
        var splitter = BuilderModuleCatalog.Find(BuilderModuleCatalog.Splitter)!;
        var entries = (layout.Splitters ?? []).Take(ProcessingGraphCompiler.MaximumNodes - Math.Min(ProcessingGraphCompiler.MaximumNodes, Nodes.Count))
            .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Id) &&
            Find(entry.Id) is null && ValidPosition(entry.Slot, entry.Cell, splitter) && entry.Outputs is >= 2 and <= 8).ToArray();
        foreach (var entry in entries)
        {
            if (Find(entry.Id) is not null)
                continue;
            Nodes.Add(new(splitter, new() { Id = entry.Id, Type = splitter.Alias }, entry.Slot, entry.Cell) { Outputs = entry.Outputs });
        }
        foreach (var entry in entries)
        {
            if (Find(entry.Id) is { IsSplitter: true } node && Find(entry.Input) is { Module.IsHost: false } producer)
                Connect(producer, node);
        }
        foreach (var entry in entries)
        {
            if (Find(entry.Id) is not { IsSplitter: true } node || Resolve(node.Id, []).SingleOrDefault() is not { } root)
                continue;
            foreach (var id in (entry.Consumers ?? []).Take(entry.Outputs))
            {
                // Layout can reroute a compiled edge through a Splitter, never introduce a new dependency.
                if (Find(id) is { IsGraphStep: true } consumer && consumer.Row.DependsOn.Contains(root) &&
                    !IsLockedEdge(consumer, root) && Connect(node, consumer))
                    consumer.Row.DependsOn.Remove(root);
            }
        }
    }

    private static bool ValidPosition(BuilderSlot slot, int cell, BuilderModule module)
        => cell is >= 0 and <= MaximumCell && BuilderModuleCatalog.Accepts(slot, module);

    public int StepIndex(BuilderNode node) => _rows.Nodes.IndexOf(node.Row);

    private ProcessingGraphDraftModel.NodeRow? FindSpine((string Id, string Alias) fixedNode)
    {
        var exact = _rows.Nodes.Find(row => Matches(row, fixedNode));
        if (exact is not null || fixedNode.Alias == "Storage")
            return exact;
        var candidates = _rows.Nodes.Where(row => string.Equals(row.Type, fixedNode.Alias, StringComparison.OrdinalIgnoreCase) &&
            (fixedNode.Alias != "RollingCombination" || row.OptionsDescriptor?.DescriptorId != RollingCombinationOptionDescriptors.MixedGain.DescriptorId))
            .Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static bool Matches(ProcessingGraphDraftModel.NodeRow row, (string Id, string Alias) fixedNode)
        => string.Equals(row.Id, fixedNode.Id, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(row.Type, fixedNode.Alias, StringComparison.OrdinalIgnoreCase);

    private static CapturePipelineConfig ReadInstallerPipeline()
    {
        using var stream = typeof(BuilderDraft).Assembly.GetManifestResourceStream(
            $"HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder.{InstallerPipelineVersion}.pipeline.json")!;
        return JsonSerializer.Deserialize<CapturePipelineConfig>(stream, Json)!;
    }
}
