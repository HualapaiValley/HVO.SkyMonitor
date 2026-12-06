using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HVO.SkyMonitor.Astronomy;

/// <summary>Encodes sky-layer snapshot JSON using RFC 8785, independently of the orbital wire format.</summary>
internal static class Rfc8785Json
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static byte[] Encode(JsonElement value, string? omittedRootProperty = null)
    {
        var output = new StringBuilder();
        try
        {
            AppendValue(output, value, omittedRootProperty);
            return StrictUtf8.GetBytes(output.ToString());
        }
        catch (InvalidOperationException exception)
        {
            // JsonElement decodes strings lazily, including detection of unpaired surrogate escapes.
            throw new JsonException("Invalid JSON string.", exception);
        }
        catch (EncoderFallbackException exception)
        {
            throw new JsonException("Invalid Unicode in JSON.", exception);
        }
    }

    private static void AppendValue(StringBuilder output, JsonElement value, string? omittedProperty = null)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                AppendObject(output, value, omittedProperty);
                break;
            case JsonValueKind.Array:
                output.Append('[');
                var separator = "";
                foreach (var item in value.EnumerateArray())
                {
                    output.Append(separator);
                    separator = ",";
                    AppendValue(output, item);
                }
                output.Append(']');
                break;
            case JsonValueKind.String:
                AppendString(output, value.GetString()!);
                break;
            case JsonValueKind.Number:
                output.Append(FormatNumber(value.GetDouble()));
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                output.Append(value.GetRawText());
                break;
            default:
                throw new JsonException("Unsupported JSON value.");
        }
    }

    private static void AppendObject(StringBuilder output, JsonElement value, string? omittedProperty)
    {
        output.Append('{');
        var separator = "";
        string? previousName = null;
        foreach (var property in value.EnumerateObject().OrderBy(static property => property.Name, StringComparer.Ordinal))
        {
            if (property.Name == previousName)
            {
                throw new JsonException($"Duplicate JSON property '{property.Name}'.");
            }
            previousName = property.Name;
            if (property.Name == omittedProperty)
            {
                continue;
            }

            output.Append(separator);
            separator = ",";
            AppendString(output, property.Name);
            output.Append(':');
            AppendValue(output, property.Value);
        }
        output.Append('}');
    }

    private static void AppendString(StringBuilder output, string value)
    {
        output.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\t': output.Append("\\t"); break;
                case '\n': output.Append("\\n"); break;
                case '\f': output.Append("\\f"); break;
                case '\r': output.Append("\\r"); break;
                case < ' ':
                    output.Append("\\u");
                    output.Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default:
                    output.Append(character);
                    break;
            }
        }
        output.Append('"');
    }

    private static string FormatNumber(double number)
    {
        if (!double.IsFinite(number))
        {
            throw new JsonException("JSON numbers must be finite binary64 values.");
        }
        if (number == 0)
        {
            return "0";
        }

        // Keep the shortest round-trip binary64 digits and apply ECMAScript's decimal placement.
        var parts = Math.Abs(number).ToString("R", CultureInfo.InvariantCulture).Split('E');
        var point = parts[0].IndexOf('.', StringComparison.Ordinal);
        var decimalPosition = point < 0 ? parts[0].Length : point;
        if (parts.Length == 2)
        {
            decimalPosition += int.Parse(parts[1], CultureInfo.InvariantCulture);
        }

        var mantissa = parts[0].Replace(".", "", StringComparison.Ordinal);
        var digits = mantissa.TrimStart('0');
        decimalPosition -= mantissa.Length - digits.Length;
        digits = digits.TrimEnd('0');

        var exponent = decimalPosition - 1;
        var sign = number < 0 ? "-" : "";
        if (exponent is < -6 or >= 21)
        {
            var coefficient = digits.Length == 1 ? digits : digits.Insert(1, ".");
            var exponentSign = exponent >= 0 ? "+" : "";
            return sign + coefficient + "e" + exponentSign + exponent.ToString(CultureInfo.InvariantCulture);
        }
        if (decimalPosition <= 0)
        {
            return sign + "0." + new string('0', -decimalPosition) + digits;
        }
        return sign + (decimalPosition >= digits.Length
            ? digits.PadRight(decimalPosition, '0')
            : digits.Insert(decimalPosition, "."));
    }
}
