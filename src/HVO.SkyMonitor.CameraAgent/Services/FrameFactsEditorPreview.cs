using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Services;

/// <summary>Ephemeral preview input and output. Evaluation, layout and raster semantics belong to the shared producer.</summary>
internal static class FrameFactsEditorPreview
{
    internal const int MaximumInputBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    internal static FrameFactsSnapshotV1 MissingSnapshot()
    {
        var facts = FrameFactsRetainedCatalog.Entries.OrderBy(entry => entry.Definition.Key, StringComparer.Ordinal)
            .Select(entry => new FrameFactsScalarV1(entry.Definition.Key, FrameFactsAvailability.Missing, FrameFactsValueKind.None,
                null, null, null, null, new("editor-no-evidence", "no-retained-facts-loaded", "Missing preview evidence"))).ToArray();
        var snapshot = new FrameFactsSnapshotV1(FrameFactsSnapshotV1.CurrentVersion, string.Empty, Array.AsReadOnly(facts));
        return snapshot with { IdentitySha256 = snapshot.ComputeIdentity() };
    }

    internal static FrameFactsSnapshotV1 ReadSnapshot(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaximumInputBytes) throw new ArgumentException("Retained facts JSON exceeds 1 MiB.", nameof(bytes));
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Retained facts JSON must be a JSON object.", nameof(bytes));
        var snapshot = document.RootElement.TryGetProperty("schemaVersion", out _)
            ? PresentationProcessingProducts.ParseMetadataFacts(bytes).FrameFacts
            : JsonSerializer.Deserialize<FrameFactsSnapshotV1>(bytes.Span, JsonOptions);
        if (snapshot is null) throw new ArgumentException("This product has no frozen Frame Facts snapshot. Load facts v3 or a snapshot v1.", nameof(bytes));
        snapshot.ToContext();
        return snapshot;
    }

    private static readonly Lazy<FrameFactsSnapshotV1> Sample = new(CreateSampleSnapshot);
    private const int SampleWidth = 1936;
    private const int SampleHeight = 1216;

    internal static IReadOnlyList<FrameFactsSampleCorner> SampleCorners(ProcessingNodeOptionsForm form)
    {
        if (!form.TryBuild(out var json, out _))
            return [];
        try
        {
            var options = (json ?? JsonSerializer.SerializeToElement(new { })).Deserialize<FrameFactsPresentationOptions>(JsonOptions)!;
            var snapshot = Sample.Value;
            var payload = FrameFactsPresentation.Create(snapshot.IdentitySha256, snapshot, options, SampleWidth, SampleHeight);
            return payload.RichText!.Corners.Select(corner => new FrameFactsSampleCorner(corner.Anchor.ToString(), corner.Font.ToString(),
                FormattableString.Invariant($"rgb({corner.Color.Red},{corner.Color.Green},{corner.Color.Blue})"),
                Math.Clamp(corner.SizeMilliPixels / 1000d * 560 / payload.WidthPixels, 6, 24),
                corner.Lines.Select(static line => string.Concat(line.Runs.Select(static run => run.Text))).ToArray())).ToArray();
        }
        catch (ArgumentException)
        {
            // Invalid draft controls are reported by the inspector; leave the sample sky available.
            return [];
        }
    }

    private static FrameFactsSnapshotV1 CreateSampleSnapshot()
    {
        var timestamp = new DateTimeOffset(2026, 10, 14, 4, 28, 31, TimeSpan.Zero);
        var facts = FrameFactsRetainedCatalog.Entries.OrderBy(static entry => entry.Definition.Key, StringComparer.Ordinal).Select(entry =>
        {
            var key = entry.Definition.Key;
            var kind = entry.Definition.Kind;
            string? text = kind == FrameFactsValueKind.Text ? key switch
            {
                "time.captureLegacyUtc" => "2026-10-14T04:28:31.000Z",
                "acquisition.scheduleProfile" => "night",
                "lineage.catalog.name" => "Sample sky",
                "environment.rainState" => "FALSE",
                _ => "sample"
            } : null;
            long? whole = kind == FrameFactsValueKind.WholeNumber ? key switch
            {
                "capture.sequence" => 1284,
                "capture.width" => SampleWidth,
                "capture.height" => SampleHeight,
                "stack.count" => 5,
                _ => 1
            } : null;
            double? number = kind == FrameFactsValueKind.Number ? key switch
            {
                "acquisition.exposureSeconds" => 8.42,
                "acquisition.gain" => 84,
                "acquisition.offset" => 10,
                "acquisition.sensorSetpointC" => -5,
                "stack.integrationSeconds" => 42.1,
                "environment.airTemperature" => 12.6,
                "environment.relativeHumidity" => 28,
                "environment.atmosphericPressure" => 92_400,
                "environment.windSpeed" => 2.2,
                _ => 0.17
            } : null;
            return new FrameFactsScalarV1(key, FrameFactsAvailability.Available, kind, text, whole, number,
                kind == FrameFactsValueKind.Timestamp ? timestamp : null,
                new("builder-synthetic-sky", "sample", "Sample preview value"));
        }).ToArray();
        var snapshot = new FrameFactsSnapshotV1(FrameFactsSnapshotV1.CurrentVersion, "", facts);
        return snapshot with { IdentitySha256 = snapshot.ComputeIdentity() };
    }

    internal static (string Image, PresentationLayerPayloadV1 Payload) Render(ProcessingNodeOptionsForm form, FrameFactsSnapshotV1 snapshot)
    {
        if (!form.TryBuild(out var json, out var diagnostics))
            throw new ArgumentException(string.Join(' ', diagnostics.Select(diagnostic => diagnostic.Message)), nameof(form));
        var options = (json ?? JsonSerializer.SerializeToElement(new { })).Deserialize<FrameFactsPresentationOptions>(JsonOptions)!;
        var width = options.WidthPixels == 0 ? ReadDimension("capture.width", SampleWidth) : options.WidthPixels;
        var height = options.HeightPixels == 0 ? ReadDimension("capture.height", SampleHeight) : options.HeightPixels;
        var payload = FrameFactsPresentation.Create(snapshot.IdentitySha256, snapshot, options, width, height);
        var layout = new ImageLayout(payload.WidthPixels, payload.HeightPixels, CameraPixelFormat.Mono8, payload.WidthPixels);
        var raster = PresentationLayerCompositor.CompositeDisplay(layout, new byte[layout.RequiredByteLength],
            [new(payload, true, PresentationRasterBlendMode.Normal, 1_000_000)]);
        return ("data:image/jpeg;base64," + Convert.ToBase64String(JpegImageCodec.EncodeToJpeg(raster.Layout, raster.Pixels, 95)), payload);

        int ReadDimension(string key, int fallback) =>
            checked((int)(snapshot.Facts.FirstOrDefault(fact => fact.Key == key)?.WholeNumber ?? fallback));
    }
}

internal sealed record FrameFactsSampleCorner(string Anchor, string Font, string Color, double Size, IReadOnlyList<string> Lines);
