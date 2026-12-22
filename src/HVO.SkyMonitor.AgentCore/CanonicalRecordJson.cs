using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace HVO.SkyMonitor.AgentCore;

/// <summary>Canonical writer settings for closed record contracts with ordered lists and no arbitrary JSON or dictionaries.</summary>
public static class CanonicalRecordJson
{
    public static JsonSerializerOptions CreateOptions(JsonSerializerOptions serializerOptions)
    {
        ArgumentNullException.ThrowIfNull(serializerOptions);
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(static typeInfo =>
        {
            if (typeInfo.Kind != JsonTypeInfoKind.Object) return;
            var order = 0;
            foreach (var property in typeInfo.Properties.OrderBy(static property => property.Name, StringComparer.Ordinal))
                property.Order = order++;
        });
        var options = new JsonSerializerOptions(serializerOptions) { TypeInfoResolver = resolver };
        options.Converters.Insert(0, new CanonicalDateTimeOffsetConverter(serializerOptions));
        options.MakeReadOnly();
        return options;
    }

    private sealed class CanonicalDateTimeOffsetConverter(JsonSerializerOptions originalOptions) : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetDateTimeOffset();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            // Write the date as the canonical DOM writer does, including escapes in its UTC offset.
            JsonSerializer.SerializeToElement(value, originalOptions).WriteTo(writer);
    }
}
