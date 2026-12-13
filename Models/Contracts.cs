using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aurex.SyncAgent;

public sealed class FlexibleDateOnlyNullableConverter : JsonConverter<DateOnly?>
{
    public override DateOnly? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            var value = reader.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            if (DateOnly.TryParse(value, out var parsedDate))
            {
                return parsedDate;
            }

            if (DateTimeOffset.TryParse(value, out var parsedDateTimeOffset))
            {
                return DateOnly.FromDateTime(parsedDateTimeOffset.UtcDateTime);
            }

            if (DateTime.TryParse(value, out var parsedDateTime))
            {
                return DateOnly.FromDateTime(parsedDateTime);
            }
        }

        throw new JsonException($"Unable to parse a date value from token {reader.TokenType}.");
    }

    public override void Write(Utf8JsonWriter writer, DateOnly? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStringValue(value.Value.ToString("yyyy-MM-dd"));
    }
}

public sealed record ScanRequest(
    [property: JsonPropertyName("credential")] string Credential,
    [property: JsonPropertyName("event_id")] string? EventId = null,
    [property: JsonPropertyName("occurred_at")] DateTimeOffset? OccurredAt = null,
    [property: JsonPropertyName("direction")] string Direction = "In",
    [property: JsonPropertyName("controller_serial")] string? ControllerSerial = null,
    [property: JsonPropertyName("door")] uint? Door = null,
    [property: JsonPropertyName("reader")] uint? Reader = null,
    [property: JsonPropertyName("event_type")] uint? EventType = null,
    [property: JsonPropertyName("controller_allowed")] bool ControllerAllowed = false);

public sealed record AccessResult(
    bool Allowed,
    string Reason,
    string? MemberId = null,
    string? MemberName = null);

public sealed record LocalMember(
    string Id,
    string FullName,
    string AccessCode,
    string MembershipStatus,
    DateOnly? ExpiryDate);

public sealed record CloudMember(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("access_code")] string? AccessCode,
    [property: JsonPropertyName("membership_status")] string MembershipStatus,
    [property: JsonConverter(typeof(FlexibleDateOnlyNullableConverter))]
    [property: JsonPropertyName("expiry_date")] DateOnly? ExpiryDate);

public sealed record MemberSnapshot(
    [property: JsonPropertyName("members")] IReadOnlyList<CloudMember> Members,
    [property: JsonPropertyName("server_time")] DateTimeOffset ServerTime);

public sealed record ControllerEvent(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("credential")] string Credential,
    [property: JsonPropertyName("occurred_at")] DateTimeOffset? OccurredAt);

public sealed record ControllerEvents(
    [property: JsonPropertyName("events")] IReadOnlyList<ControllerEvent> Events);

public sealed record OutboxItem(long Id, string EventId, string Payload, int Attempts);

public sealed record RemoteCommand(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("member_id")] string? MemberId,
    [property: JsonPropertyName("member_name")] string? MemberName,
    [property: JsonPropertyName("card_number")] string? CardNumber,
    [property: JsonPropertyName("expiry_date")] DateOnly? ExpiryDate,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt);

public sealed record RemoteCommands(
    [property: JsonPropertyName("commands")] IReadOnlyList<RemoteCommand> Commands);

public sealed record CommandResult(string Status, string? Message);

public sealed record ControllerCardCommand(
    long Id,
    string CommandType,
    uint CardNumber,
    string Payload,
    int RetryCount);

public sealed record ControllerCardPayload(
    uint CardNumber,
    string MemberName,
    DateOnly? ExpiryDate);

public sealed record ZojeRequest(
    [property: JsonPropertyName("id")] uint Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("taskNo")] uint TaskNo,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("data")] JsonElement Data);

public sealed record ZojeResponse(
    [property: JsonPropertyName("id")] uint Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("taskNo")] uint TaskNo,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("code")] JsonElement Code,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("Serial")] string? Serial,
    [property: JsonPropertyName("data")] JsonElement Data);
