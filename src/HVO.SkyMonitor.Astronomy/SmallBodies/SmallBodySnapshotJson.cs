using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.Astronomy.SmallBodies;

/// <summary>Canonical materialization and integrity checks for immutable v1 snapshots.</summary>
public static class SmallBodySnapshotJson
{
    public const int MaximumBodies = 32;
    public const int MaximumKnots = 1024;
    public const int MaximumWireBytes = 2 * 1024 * 1024;
    public const int MaximumDecodedWireBytes = 4 * 1024 * 1024;
    public const int MaximumPayloadBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new UtcConverter(), new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static SmallBodySnapshot Read(ReadOnlyMemory<byte> manifestBytes, ReadOnlyMemory<byte> payloadBytes)
    {
        var manifest = Decode<SmallBodyManifest>(manifestBytes);
        var payload = Decode<SmallBodyEphemerisPayload>(payloadBytes);
        SmallBodyValidation.Manifest(manifest, payload);
        Require(manifest.NormalizedPayloadBytes == payloadBytes.Length &&
            manifest.NormalizedPayloadSha256 == Digest(payloadBytes.Span), "Payload integrity failure.");
        return new(manifest, payload);
    }

    public static (byte[] Manifest, byte[] Payload) Write(SmallBodySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return (Encode(snapshot.Manifest), Encode(snapshot.Payload));
    }

    public static SmallBodySnapshot Create(SmallBodyManifest manifest, SmallBodyEphemerisPayload payload)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(payload);
        var bytes = Encode(payload);
        Require(bytes.Length <= MaximumPayloadBytes, "Payload size exceeds the v1 limit.");
        manifest = manifest with { NormalizedPayloadBytes = bytes.Length, NormalizedPayloadSha256 = Digest(bytes) };
        manifest = manifest with { ManifestSha256 = Hash(manifest, "manifestSha256") };
        SmallBodyValidation.Manifest(manifest, payload);
        return new(manifest, payload);
    }

    public static SmallBodyObserverBinding BindObserver(ObserverLocation observer, SmallBodyHeightDatum datum,
        string? locationId = null, int? locationVersion = null)
    {
        var binding = new SmallBodyObserverBinding(observer.LatitudeDegrees, observer.LongitudeDegrees, observer.ElevationMeters,
            datum, "", locationId, locationVersion);
        binding = binding with { ObserverBindingSha256 = Hash(binding, "observerBindingSha256") };
        SmallBodyValidation.Observer(binding);
        return binding;
    }

    public static SmallBodyEphemerisSeries ReadSeries(ReadOnlyMemory<byte> bytes)
    {
        var series = Decode<SmallBodyEphemerisSeries>(bytes);
        SmallBodyValidation.Series(series);
        return series;
    }

    internal static SmallBodyEphemerisSeries SealSeries(SmallBodyEphemerisSeries series)
    {
        series = series with { RecordSha256 = RecordDigest(series) };
        SmallBodyValidation.Series(series);
        return series;
    }

    internal static string RecordDigest(SmallBodyEphemerisSeries series)
    {
        var fields = JsonSerializer.SerializeToElement(series, Options).EnumerateObject()
            .Where(static field => field.Name is not ("recordSha256" or "seriesRetrievedUtc" or "carriedForward" or "originManifestSha256"))
            .ToDictionary(static field => field.Name, static field => field.Value, StringComparer.Ordinal);
        return Digest(Encode(fields));
    }

    internal static byte[] Encode<T>(T value) => Rfc8785Json.Encode(JsonSerializer.SerializeToElement(value, Options));
    internal static string Hash<T>(T value, string omitted) =>
        Digest(Rfc8785Json.Encode(JsonSerializer.SerializeToElement(value, Options), omitted));
    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static bool IsDigest(string? text) => text is { Length: 64 } &&
        text.All(static c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F');

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new JsonException(message);
    }

    private static T Decode<T>(ReadOnlyMemory<byte> bytes) where T : class
    {
        Require(bytes.Length is > 0 and <= MaximumPayloadBytes, "Invalid small-body JSON size.");
        using var document = JsonDocument.Parse(bytes);
        // Validate duplicate keys and Unicode before binding typed data.
        Require(bytes.Span.SequenceEqual(Rfc8785Json.Encode(document.RootElement)), "Expected RFC 8785 canonical JSON.");
        var value = document.RootElement.Deserialize<T>(Options) ?? throw new JsonException("Expected a small-body object.");
        Require(bytes.Span.SequenceEqual(Encode(value)), "Invalid v1 field representation.");
        return value;
    }

    private sealed class UtcConverter : JsonConverter<DateTimeOffset>
    {
        private const string Format = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'";

        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            DateTimeOffset.TryParseExact(reader.GetString(), Format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var utc)
                ? utc : throw new JsonException("Expected an ISO 8601 UTC timestamp.");

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        {
            Require(value.Offset == TimeSpan.Zero, "Expected UTC.");
            writer.WriteStringValue(value.ToString(Format, CultureInfo.InvariantCulture));
        }
    }
}
