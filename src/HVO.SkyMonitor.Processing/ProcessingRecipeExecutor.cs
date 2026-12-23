using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.Processing;

public sealed class ProcessingRecipeExecutor : IProcessingRecipeExecutor
{
    private readonly Dictionary<string, IProcessingRecipe> _recipes;

    public ProcessingRecipeExecutor(IEnumerable<IProcessingRecipe>? recipes = null)
    {
        var selected = recipes?.ToArray();
        if (selected is null || selected.Length == 0)
        {
            selected = BuiltInProcessingRecipes.CreateAll();
        }
        _recipes = selected.ToDictionary(
            static recipe => recipe.Definition.Name,
            StringComparer.Ordinal);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The executor boundary converts unexpected recipe failures into stable terminal outcomes.")]
    public async ValueTask<ProcessingOutcome> ExecuteAsync(
        ProcessingExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.RecipeName) ||
            !_recipes.TryGetValue(request.RecipeName, out var recipe))
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.UnknownRecipe,
                nameof(request.RecipeName));
        }
        if (request.Inputs is null || request.Input is null ||
            string.IsNullOrWhiteSpace(request.OutputVariant) ||
            !ProcessingIdentity.IsValidUtf16(request.OutputVariant))
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidOptions,
                nameof(request));
        }
        if (!ProcessingIdentity.IsValidUtf16(request.Input.Variant) ||
            !ProcessingIdentity.IsValidUtf16(request.Input.RecipeIdentitySha256))
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidSelector,
                nameof(request.Input));
        }
        if (request.Inputs.Any(static input => !IsValidInput(input)))
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidInput,
                nameof(request.Inputs));
        }
        if (request.InputArtifactId == Guid.Empty ||
            request.InputArtifactId is { } inputArtifactId &&
            (request.Inputs.Count(input => input.ArtifactId == inputArtifactId) != 1 ||
             !ProcessingRecipeSupport.Matches(
                 request.Inputs.Single(input => input.ArtifactId == inputArtifactId),
                 request.Input)))
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidInput,
                nameof(request.InputArtifactId));
        }
        if (!IsValidAnnotation(request.Annotation))
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidAnnotation,
                nameof(request.Annotation));
        }
        if (!AreValidAuxiliaryInputs(request.AuxiliaryInputs))
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidInput,
                nameof(request.AuxiliaryInputs));
        }

        ProcessingRecipeIdentity identity;
        try
        {
            var normalized = recipe is ExposureMeasurementRecipe
                ? ExposureMeasurementRecipe.NormalizeOptions(request)
                : recipe.NormalizeOptions(request.Options);
            var effective = ProcessingIdentity.BindExecutionInputs(
                normalized,
                request.Input,
                request.Annotation,
                request.AuxiliaryInputs,
                BuiltInProcessingRecipes.ResolveDeliveredBayerPhase(request));
            identity = ProcessingIdentity.CreateRecipeIdentity(recipe.Definition, effective);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidOptions,
                nameof(request.Options));
        }
        catch (ArgumentException)
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidOptions,
                nameof(request.Options));
        }
        catch (InvalidDataException)
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidOptions,
                nameof(request.Options));
        }
        catch (InvalidOperationException)
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.ExecutionFailed,
                nameof(request.Options));
        }
        catch (Exception)
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.ExecutionFailed,
                nameof(request.Options));
        }

        try
        {
            return await recipe.ExecuteAsync(request, identity, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException)
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidLayout,
                nameof(request.Inputs));
        }
        catch (OverflowException)
        {
            return ProcessingOutcome.TerminalFailure(
                ProcessingReasonCodes.InvalidLayout,
                nameof(request.Inputs));
        }
        catch (InvalidOperationException)
        {
            return ProcessingOutcome.TerminalFailure(ProcessingReasonCodes.ExecutionFailed);
        }
        catch (Exception)
        {
            return ProcessingOutcome.TerminalFailure(ProcessingReasonCodes.ExecutionFailed);
        }
    }

    private static bool IsValidInput(ProcessingArtifact? input)
    {
        if (input is null || input.ArtifactId == Guid.Empty || !Enum.IsDefined(input.Role) ||
            string.IsNullOrWhiteSpace(input.Variant) || !ProcessingIdentity.IsValidUtf16(input.Variant) ||
            string.IsNullOrWhiteSpace(input.MediaType) || !ProcessingIdentity.IsValidUtf16(input.MediaType) ||
            !ProcessingIdentity.IsValidUtf16(input.SchemaVersion) ||
            input.RecipeIdentitySha256 is not { Length: 64 } ||
            !input.RecipeIdentitySha256.All(Uri.IsHexDigit) ||
            input.CreatedUtc.Offset != TimeSpan.Zero || input.Integration < TimeSpan.Zero ||
            input.Compatibility is not { } compatibility)
        {
            return false;
        }

        var conditions = input.Conditions;
        return !string.IsNullOrWhiteSpace(compatibility.Rig) &&
            ProcessingIdentity.IsValidUtf16(compatibility.Rig) &&
            !string.IsNullOrWhiteSpace(compatibility.Orientation) &&
            ProcessingIdentity.IsValidUtf16(compatibility.Orientation) &&
            !string.IsNullOrWhiteSpace(compatibility.Calibration) &&
            ProcessingIdentity.IsValidUtf16(compatibility.Calibration) &&
            !string.IsNullOrWhiteSpace(compatibility.Mask) &&
            ProcessingIdentity.IsValidUtf16(compatibility.Mask) &&
            !string.IsNullOrWhiteSpace(compatibility.Sensor) &&
            ProcessingIdentity.IsValidUtf16(compatibility.Sensor) &&
            !string.IsNullOrWhiteSpace(compatibility.SetpointRegime) &&
            ProcessingIdentity.IsValidUtf16(compatibility.SetpointRegime) &&
            !string.IsNullOrWhiteSpace(compatibility.ProcessingProfile) &&
            ProcessingIdentity.IsValidUtf16(compatibility.ProcessingProfile) &&
            (compatibility.LocationIdentitySha256 is null ||
                compatibility.LocationIdentitySha256.Length == 64 &&
                compatibility.LocationIdentitySha256.All(Uri.IsHexDigit)) &&
            (conditions is null || double.IsFinite(conditions.Gain) && conditions.Gain >= 0 &&
                (!conditions.Offset.HasValue || double.IsFinite(conditions.Offset.Value)) &&
                (!conditions.TemperatureC.HasValue || double.IsFinite(conditions.TemperatureC.Value)));
    }

    private static bool IsValidAnnotation(ProcessingAnnotationInput? annotation)
    {
        if (annotation is null)
        {
            return true;
        }
        if (annotation.ProvenanceSha256 is not { Length: 64 } ||
            !annotation.ProvenanceSha256.All(Uri.IsHexDigit) ||
            annotation.Objects is null || annotation.Segments is null ||
            !IsFiniteNonZero(annotation.Transform.ScaleX) ||
            !IsFiniteNonZero(annotation.Transform.ScaleY) ||
            !double.IsFinite(annotation.Transform.OffsetX) ||
            !double.IsFinite(annotation.Transform.OffsetY) ||
            annotation.Objects.Any(static item => item is null ||
                string.IsNullOrWhiteSpace(item.Id) || !ProcessingIdentity.IsValidUtf16(item.Id) ||
                item.DisplayName is null || !ProcessingIdentity.IsValidUtf16(item.DisplayName) ||
                !IsFinite(item.Pixel.X, item.Pixel.Y)) ||
            annotation.Segments.Any(static item => item is null ||
                string.IsNullOrWhiteSpace(item.ConstellationId) ||
                !ProcessingIdentity.IsValidUtf16(item.ConstellationId) ||
                !IsFinite(item.FromPixel.X, item.FromPixel.Y) ||
                !IsFinite(item.ToPixel.X, item.ToPixel.Y)))
        {
            return false;
        }

        var overlay = annotation.ProjectionOverlay;
        var projectionValid = overlay is null ||
            double.IsFinite(overlay.ImageCircleRadius) && overlay.ImageCircleRadius > 0 &&
            IsFinite(overlay.Center.X, overlay.Center.Y) &&
            IsFinite(overlay.North.X, overlay.North.Y) &&
            IsFinite(overlay.East.X, overlay.East.Y) &&
            IsFinite(overlay.South.X, overlay.South.Y) &&
            IsFinite(overlay.West.X, overlay.West.Y);
        var metadata = annotation.MetadataOverlay;
        return projectionValid && (metadata is null ||
            metadata.Scale is >= 1 and <= 4 && metadata.Inset is >= 0 and <= 64 &&
            metadata.LineSpacing is >= 0 and <= 16 &&
            ValidLines(metadata.TopLeft) && ValidLines(metadata.TopRight) &&
            ValidLines(metadata.BottomLeft) && ValidLines(metadata.BottomRight));

        static bool IsFinite(double x, double y) => double.IsFinite(x) && double.IsFinite(y);
        static bool IsFiniteNonZero(double value) => double.IsFinite(value) && value != 0;
        static bool ValidLines(IReadOnlyList<string>? lines) => lines is { Count: <= 8 } &&
            lines.All(static line => !string.IsNullOrWhiteSpace(line) && line.Length <= 64 &&
                ProcessingIdentity.IsValidUtf16(line) && !line.Any(char.IsControl));
    }

    private static bool AreValidAuxiliaryInputs(IReadOnlyList<ProcessingAuxiliaryInput>? inputs)
    {
        if (inputs is null)
        {
            return true;
        }
        if (inputs.Count > 32 || inputs.Any(static input => input is null ||
                string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 64 ||
                !ProcessingIdentity.IsValidUtf16(input.Name)) ||
            inputs.Select(static input => input.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inputs.Count)
        {
            return false;
        }
        foreach (var input in inputs)
        {
            if (input.Kind == ProcessingAuxiliaryInputKind.Artifact)
            {
                if (input.Selector is null ||
                    !ProcessingIdentity.IsValidUtf16(input.Selector.Variant) ||
                    !ProcessingIdentity.IsValidUtf16(input.Selector.RecipeIdentitySha256) ||
                    input.SchemaVersion is not null ||
                    input.IdentitySha256 is not null || !input.Payload.IsEmpty || input.ArtifactId == Guid.Empty)
                {
                    return false;
                }
            }
            else if (input.Kind == ProcessingAuxiliaryInputKind.CanonicalJson)
            {
                if (input.Selector is not null || string.IsNullOrWhiteSpace(input.SchemaVersion) ||
                    !ProcessingIdentity.IsValidUtf16(input.SchemaVersion) ||
                    input.ArtifactId is not null ||
                    input.IdentitySha256 is not { Length: 64 } ||
                    !input.IdentitySha256.All(Uri.IsHexDigit) ||
                    input.ChecksumSha256 is { } checksum &&
                        (checksum.Length != 64 || !checksum.All(Uri.IsHexDigit)) || input.Payload.IsEmpty ||
                    !string.Equals(
                        ProcessingIdentity.ComputePayloadSha256(input.Payload),
                        input.ChecksumSha256 ?? input.IdentitySha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                try
                {
                    using var document = JsonDocument.Parse(input.Payload);
                    if (!HasCanonicalPropertyOrder(document.RootElement))
                    {
                        return false;
                    }
                    // Once objects are in ordinal order, the DOM writer produces the canonical
                    // bytes directly, including normal JSON escaping and compact formatting.
                    var canonical = JsonSerializer.SerializeToUtf8Bytes(document.RootElement);
                    if (!canonical.AsSpan().SequenceEqual(input.Payload.Span))
                    {
                        return false;
                    }
                }
                catch (JsonException)
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasCanonicalPropertyOrder(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? previous = null;
            foreach (var property in element.EnumerateObject())
            {
                var name = property.Name;
                if (StringComparer.Ordinal.Compare(previous, name) >= 0 ||
                    !names.Add(name) || !HasCanonicalPropertyOrder(property.Value))
                {
                    return false;
                }
                previous = name;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (!HasCanonicalPropertyOrder(item))
                {
                    return false;
                }
            }
        }
        return true;
    }
}
