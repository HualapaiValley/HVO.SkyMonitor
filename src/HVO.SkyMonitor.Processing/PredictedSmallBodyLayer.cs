using System.Collections.Immutable;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.Imaging;

namespace HVO.SkyMonitor.Processing;

public enum SmallBodyLayerState { Disabled, GeometryUnavailable, ObserverMismatch, SnapshotUnavailable, TimeDataUnavailable, Evaluated }

public sealed record SmallBodyLayerPoint(DateTimeOffset Utc, SmallBodyPositionProduct? Position,
    SmallBodyEvaluationUnavailableReason? UnavailableReason, bool JoinPrevious);
public sealed record SmallBodyLayerTrack(string SpkId, ImmutableArray<SmallBodyLayerPoint> Points);
public sealed record SmallBodyLayerEvidence(string DescriptorSha256, OrbitalUtcInterval Exposure, string? ManifestSha256,
    SmallBodyLayerState State, ImmutableArray<SmallBodyLayerTrack> Tracks);

/// <summary>Builds an independent opt-in annotation from retained small-body evaluations.</summary>
public static class PredictedSmallBodyLayer
{
    public const string LayerKind = "PredictedSmallBodyLayer";
    public const string ProducerVersion = "predicted-small-body-layer-v1";
    public const string EvidenceRecipe = "capture-small-body-evidence";
    public const string EvidenceSchema = "hvo-capture-small-body-evidence-v1";
    public const string EvidenceMediaType = "application/vnd.hvo.capture-small-body-evidence+json";
    public static ProcessingNodeOptionsDescriptor OptionsDescriptor { get; } = new(
        "predicted-small-body-layer-options-v1", LayerKind, ProducerVersion,
        "Predicted comet and asteroid layer",
        "Produce a separate layer from the local ephemeris and the capture's timing and configured rig.",
        [
            ProcessingOptionDescriptor.Text("outputVariant", "outputVariant", "Small-body layer output variant",
                "Bind the Overlay manifest's small-body input to this variant.", "capture-small-bodies-v1", 96, isIdentifier: true)
        ]);

    private const int MaximumEvidenceBytes = 256 * 1024;
    private static readonly PresentationColor Ink = new(132, 217, 218);

    public static SmallBodyLayerEvidence ReadEvidence(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumEvidenceBytes)
            throw new InvalidDataException("Small-body presentation evidence exceeds its byte bound.");
        try
        {
            var evidence = CaptureOrbitalPredictionJson.Deserialize<SmallBodyLayerEvidence>(bytes);
            Validate(evidence);
            if (!bytes.SequenceEqual(OrbitalContract.SerializeCanonical(evidence)))
                throw new InvalidDataException("Small-body presentation evidence is not canonical.");
            return evidence;
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or ArgumentException)
        {
            throw new InvalidDataException("Small-body presentation evidence is invalid.", exception);
        }
    }

    public static ProcessingProduct CreateEvidence(SmallBodyLayerEvidence evidence, string variant, ProcessingArtifact raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        Validate(evidence);
        if (evidence.DescriptorSha256 != raw.DescriptorIdentitySha256)
            throw new InvalidDataException("Small-body evidence belongs to a different capture.");
        var bytes = OrbitalContract.SerializeCanonical(evidence);
        if (bytes.Length > MaximumEvidenceBytes)
            throw new InvalidDataException("Small-body presentation evidence exceeds its byte bound.");
        var hash = ProcessingIdentity.ComputePayloadSha256(bytes);
        var recipe = ProcessingIdentity.CreateRecipeIdentity(new(EvidenceRecipe, "1.0.0", ProducerVersion, ProcessingOperationKind.Transform),
            CaptureContractJson.SerializeToElement(new { EvidenceSchema, hash }));
        return ProcessingRecipeSupport.CreateProduct(FrameArtifactRole.Metadata, variant, EvidenceMediaType, null, bytes,
            recipe, [new(EvidenceRecipe, ProducerVersion)], [raw], raw.Integration, raw.Compatibility,
            ProcessingProductKind.Metadata, EvidenceSchema, hash);
    }

    public static PresentationLayerPayloadV1 CreatePayload(SmallBodyLayerEvidence evidence, string sourceSha256, int width, int height)
    {
        Validate(evidence);
        var markers = new List<PresentationMarkerV1>();
        var lines = new List<PresentationSegmentV1>();
        var text = new List<PresentationTextBlockV1>();
        foreach (var track in evidence.Tracks)
        {
            PixelPoint? previous = null;
            PixelPoint? label = null;
            foreach (var sample in track.Points)
            {
                var pixel = EligiblePixel(sample);
                if (sample.JoinPrevious && previous is { } from && pixel is { } to && from != to)
                    lines.Add(new(from, to, 1, Ink));
                label ??= pixel;
                previous = pixel;
            }
            if (label is { } point)
            {
                markers.Add(new(point, 3, Ink));
                // SPK IDs use a short ASCII label and are stable across changing source display names.
                if (point.X + 6 + (track.SpkId.Length * 7) < width && point.Y >= 0 && point.Y + 9 < height)
                    text.Add(new(PresentationTextAnchor.Point, new(point.X + 6, point.Y), [track.SpkId], 1, 0, 1, Ink));
            }
        }
        if (markers.Count > 0 && width >= 196 && height >= 20)
            text.Insert(0, new(PresentationTextAnchor.TopLeft, default, ["COMETS / ASTEROIDS", "PREDICTED POSITIONS"], 1, 3, 1, Ink));
        return PresentationLayerPayloadJson.Create(sourceSha256, width, height, markers, lines, textBlocks: text);
    }

    private static PixelPoint? EligiblePixel(SmallBodyLayerPoint sample) =>
        sample.Position is { LabelDisposition: not SmallBodyLabelDisposition.Withheld } position ? position.Pixel : null;

    private static void Validate(SmallBodyLayerEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (!OrbitalContract.IsSha256(evidence.DescriptorSha256) || evidence.Exposure is null ||
            !Enum.IsDefined(evidence.State) || evidence.Tracks.IsDefault ||
            evidence.Tracks.Length > SmallBodySnapshotJson.MaximumBodies ||
            (evidence.State == SmallBodyLayerState.Evaluated
                ? !OrbitalContract.IsSha256(evidence.ManifestSha256)
                : !evidence.Tracks.IsEmpty || evidence.ManifestSha256 is not null))
            throw new InvalidDataException("Small-body presentation evidence is invalid.");
        evidence.Exposure.Validate();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in evidence.Tracks)
        {
            if (track is null || track.SpkId is not { Length: > 0 and <= 12 } || !track.SpkId.All(char.IsAsciiDigit) ||
                !identities.Add(track.SpkId) || track.Points.IsDefaultOrEmpty || track.Points.Length > 3)
                throw new InvalidDataException("Small-body presentation track is invalid.");
            SmallBodyLayerPoint? prior = null;
            foreach (var point in track.Points)
            {
                if (point is null || point.Utc.Offset != TimeSpan.Zero || point.Utc < evidence.Exposure.StartUtc ||
                    point.Utc > evidence.Exposure.EndUtc || point.Utc <= prior?.Utc ||
                    (point.Position is { } position
                        ? position.Identity.SpkId != track.SpkId || position.Provenance.ManifestSha256 != evidence.ManifestSha256 ||
                            position.Ephemeris.Utc != point.Utc || point.UnavailableReason is not null
                        : point.UnavailableReason is null) ||
                    point.JoinPrevious && (prior is null || EligiblePixel(prior) is null || EligiblePixel(point) is null))
                    throw new InvalidDataException("Small-body presentation point is invalid.");
                prior = point;
            }
        }
    }
}
