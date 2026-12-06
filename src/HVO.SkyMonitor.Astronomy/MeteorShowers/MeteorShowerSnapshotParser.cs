using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.Astronomy.MeteorShowers;

/// <summary>Verifies a local snapshot's exact file and canonical content digests before exposing its facts.</summary>
public static partial class MeteorShowerSnapshotParser
{
    private static readonly JsonSerializerOptions SchemaOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters =
        {
            new UtcTimestampConverter(),
            new ExactEnumConverter<MeteorShowerStatus>(),
            new ExactEnumConverter<MeteorShowerNominalActivitySource>("IAU-MDC", MeteorShowerNominalActivitySource.IauMdc),
            new ExactEnumConverter<MeteorShowerPeakTimeSource>(),
            new ExactEnumConverter<MeteorShowerPeakProfile>(),
            new ExactEnumConverter<MeteorShowerActivityConfidence>()
        }
    };

    public static MeteorShowerSnapshotReadResult Parse(ReadOnlyMemory<byte> utf8, string expectedRawSha256)
    {
        if (utf8.Length > MeteorShowerSnapshot.MaximumBytes)
        {
            return new(null, MeteorShowerSnapshotUnavailableReason.SizeLimitExceeded);
        }

        var rawSha256 = Convert.ToHexString(SHA256.HashData(utf8.Span));
        if (expectedRawSha256 != rawSha256)
        {
            return new(null, MeteorShowerSnapshotUnavailableReason.HashMismatch, rawSha256);
        }

        byte[] canonical;
        try
        {
            using var document = JsonDocument.Parse(utf8);
            canonical = Rfc8785Json.Encode(document.RootElement, "snapshotSha256");
        }
        catch (JsonException)
        {
            return new(null, MeteorShowerSnapshotUnavailableReason.InvalidJson, rawSha256);
        }

        try
        {
            var snapshot = Deserialize(utf8.Span);
            if (snapshot is null || !IsSha256(snapshot.SnapshotSha256))
            {
                return new(null, MeteorShowerSnapshotUnavailableReason.InvalidSchema, rawSha256);
            }
            if (Convert.ToHexString(SHA256.HashData(canonical)) != snapshot.SnapshotSha256)
            {
                return new(null, MeteorShowerSnapshotUnavailableReason.SnapshotHashMismatch, rawSha256);
            }

            var failure = Validate(snapshot);
            return new(failure == MeteorShowerSnapshotUnavailableReason.None ? snapshot : null, failure, rawSha256);
        }
        catch (JsonException)
        {
            return new(null, MeteorShowerSnapshotUnavailableReason.InvalidSchema, rawSha256);
        }
    }

    // The defensive runtime tests also read intentionally invalid source/forecast pairs.
    internal static MeteorShowerSnapshot? Deserialize(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize<MeteorShowerSnapshot>(utf8, SchemaOptions);

    private sealed class UtcTimestampConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || reader.GetString()?.EndsWith('Z') != true ||
                !reader.TryGetDateTimeOffset(out var timestamp))
            {
                throw new JsonException("Expected an ISO-8601 UTC timestamp ending in Z.");
            }
            return timestamp;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.UtcDateTime);
    }

    private sealed class ExactEnumConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
    {
        private readonly Dictionary<string, TEnum> values = Enum.GetValues<TEnum>()
            .ToDictionary(static value => value.ToString(), StringComparer.Ordinal);
        private readonly string? alias;
        private readonly TEnum aliasValue;

        public ExactEnumConverter()
        {
        }

        public ExactEnumConverter(string alias, TEnum aliasValue)
        {
            this.alias = alias;
            this.aliasValue = aliasValue;
            values.Remove(aliasValue.ToString());
            values.Add(alias, aliasValue);
        }

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && reader.GetString() is { } name && values.TryGetValue(name, out var value)
                ? value : throw new JsonException($"Invalid {typeof(TEnum).Name}.");

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
            writer.WriteStringValue(alias is not null && EqualityComparer<TEnum>.Default.Equals(value, aliasValue)
                ? alias : value.ToString());
    }
}
