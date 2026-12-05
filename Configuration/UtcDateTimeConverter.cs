using System.Text.Json;
using System.Text.Json.Serialization;

namespace FestiveGuestAPI.Configuration;

/// <summary>
/// Reads every date a request sends as UTC. The app sends plain dates ("2026-12-20"), which arrive with Kind
/// Unspecified, and Azure Tables refuses those ("Azure SDK requires it to be UTC"): saving a room or a trip with a date
/// from the app failed with a 500. A date with no zone is taken as UTC; one with an offset is converted to UTC.
/// </summary>
public sealed class UtcDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetDateTime();
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
