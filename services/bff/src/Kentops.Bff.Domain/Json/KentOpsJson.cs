using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kentops.Bff.Domain.Json;

/// <summary>
/// JSON conventions for the whole BFF: camelCase, enums as lowercase strings, UTC timestamps with a "Z" suffix.
/// </summary>
public static class KentOpsJson
{
    /// <summary>Options for stream envelopes. Null members are omitted (incident-event.v1 has additionalProperties: false).</summary>
    public static JsonSerializerOptions Events { get; } = Create(JsonIgnoreCondition.WhenWritingNull);

    /// <summary>Options for the HTTP API. Null members are kept (for example latestAnalysis: null).</summary>
    public static JsonSerializerOptions Http { get; } = Create(JsonIgnoreCondition.Never);

    /// <summary>Adds the same conventions to the minimal API JSON options.</summary>
    public static void ConfigureHttp(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        options.Converters.Add(new UtcDateTimeOffsetConverter());
    }

    private static JsonSerializerOptions Create(JsonIgnoreCondition nullHandling)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = nullHandling,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        options.Converters.Add(new UtcDateTimeOffsetConverter());
        return options;
    }
}

/// <summary>Reads RFC 3339 timestamps and writes them in UTC with millisecond precision and a "Z" suffix.</summary>
public sealed class UtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString() ?? throw new JsonException("Timestamp expected.");
        return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime().ToString(Format, CultureInfo.InvariantCulture));
}
