using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Wrapped.Models;

/// <summary>
/// Deserializes JSON numbers, numeric strings, floating-point values, or empty strings into nullable Int64.
/// Handles PostgreSQL bigint string serialization and fractional ms values from Tracearr.
/// </summary>
public sealed class FlexibleNullableInt64Converter : JsonConverter<long?>
{
    public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l))
                {
                    return l;
                }

                if (reader.TryGetDouble(out var d))
                {
                    return (long)Math.Round(d);
                }

                return null;
            case JsonTokenType.String:
                var s = reader.GetString();
                if (string.IsNullOrWhiteSpace(s))
                {
                    return null;
                }

                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLong))
                {
                    return parsedLong;
                }

                if (double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var parsedDouble))
                {
                    return (long)Math.Round(parsedDouble);
                }

                return null;
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
    {
        if (value.HasValue)
        {
            writer.WriteNumberValue(value.Value);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}

/// <summary>
/// Deserializes JSON numbers, numeric strings, or floats into non-nullable Int64 (defaulting to 0).
/// </summary>
public sealed class FlexibleInt64Converter : JsonConverter<long>
{
    private static readonly FlexibleNullableInt64Converter Inner = new();

    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Inner.Read(ref reader, typeof(long?), options) ?? 0L;

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);
}

/// <summary>
/// Deserializes JSON numbers, numeric strings, or empty strings into nullable Int32.
/// </summary>
public sealed class FlexibleNullableInt32Converter : JsonConverter<int?>
{
    private static readonly FlexibleNullableInt64Converter Inner = new();

    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var val = Inner.Read(ref reader, typeof(long?), options);
        return val.HasValue ? (int)val.Value : null;
    }

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        if (value.HasValue)
        {
            writer.WriteNumberValue(value.Value);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}
