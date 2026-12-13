using System.Globalization;
using System.Text.Json;
using Aurex.SyncAgent.Configuration;
using Microsoft.Extensions.Options;

namespace Aurex.SyncAgent.Services;

public sealed class ZojeCallbackHandler(
    AccessCoordinator coordinator,
    LocalStore store,
    IOptions<AgentOptions> options,
    ILogger<ZojeCallbackHandler> logger)
{
    private readonly ControllerOptions _options = options.Value.Controller;

    public async Task<object> HandleAsync(ZojeRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var serial = StringValue(request.Data, "Serial");
            if (!string.IsNullOrWhiteSpace(_options.Serial) &&
                !string.Equals(serial, _options.Serial, StringComparison.Ordinal))
            {
                return Response(request, 5, "Controller serial does not match this agent.");
            }

            return NormalizeMethod(request.Method) switch
            {
                "Status" => await HandleStatusAsync(request, serial, cancellationToken),
                "CardEvent" => await HandleCardEventAsync(request, serial, cancellationToken),
                "AlarmEvent" => ResponseWithIndex(request, 0, ""),
                _ => Response(request, 1, $"Unsupported callback method: {request.Method}")
            };
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to process ZOJE callback {Method}", request.Method);
            return Response(request, 2, exception.Message);
        }
    }

    private async Task<object> HandleStatusAsync(
        ZojeRequest request,
        string serial,
        CancellationToken cancellationToken)
    {
        await store.UpdateControllerStatusAsync(
            serial,
            StringValue(request.Data, "Firmware"),
            request.Data.TryGetProperty("DoorStatus", out var doors) ? doors.GetRawText() : null,
            cancellationToken);
        return Response(request, 0, "");
    }

    private async Task<object> HandleCardEventAsync(
        ZojeRequest request,
        string serial,
        CancellationToken cancellationToken)
    {
        var credential = StringValue(request.Data, "Card");
        var index = UIntValue(request.Data, "Index");
        var time = StringValue(request.Data, "Time");
        var pass = UIntValue(request.Data, "Pass") == 1;
        var reader = UIntValue(request.Data, "Reader");
        var apbEnabled = UIntValue(request.Data, "APBOn") == 1;
        var directionValue = apbEnabled ? UIntValue(request.Data, "APBInOut") : reader;
        var direction = directionValue == 1 ? "Out" : "In";
        var eventId = $"{serial}:{index}:{time}:{credential}";

        var result = await coordinator.ProcessAsync(
            new ScanRequest(
                Credential: credential,
                EventId: eventId,
                OccurredAt: ParseControllerTime(time),
                Direction: direction,
                ControllerSerial: serial,
                Door: UIntValue(request.Data, "Door"),
                Reader: reader,
                EventType: UIntValue(request.Data, "EventType"),
                ControllerAllowed: pass),
            cancellationToken,
            gateAlreadyOpened: pass);

        logger.LogInformation(
            "ZOJE CardEvent {Index}: direction {Direction}, controller pass {Pass}, agent allowed {Allowed}, reason {Reason}",
            index,
            direction,
            pass,
            result.Allowed,
            result.Reason);

        return ResponseWithIndex(request, 0, "");
    }

    private static object Response(ZojeRequest request, int code, string message) => new
    {
        method = request.Method,
        code,
        taskNo = request.TaskNo,
        version = request.Version,
        id = request.Id,
        message
    };

    private static object ResponseWithIndex(ZojeRequest request, int code, string message) => new
    {
        method = request.Method,
        code,
        taskNo = request.TaskNo,
        version = request.Version,
        id = request.Id,
        message,
        data = new { Index = UIntValue(request.Data, "Index") }
    };

    private static string StringValue(JsonElement data, string name)
    {
        if (!TryGetPropertyIgnoreCase(data, name, out var value)) return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
    }

    private static uint UIntValue(JsonElement data, string name)
    {
        if (!TryGetPropertyIgnoreCase(data, name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out var number)) return number;
        return uint.TryParse(value.ToString(), out number) ? number : 0;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement data, string name, out JsonElement value)
    {
        if (data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty(name, out value)) return true;

            foreach (var property in data.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string NormalizeMethod(string value)
    {
        return value.Trim() switch
        {
            "AcsEvent" => "CardEvent",
            "Event" => "CardEvent",
            "AcsStatus" => "Status",
            "CardEvent" => "CardEvent",
            "Status" => "Status",
            "AlarmEvent" => "AlarmEvent",
            _ => value.Trim()
        };
    }

    private static DateTimeOffset? ParseControllerTime(string value)
    {
        return DateTime.TryParseExact(
            value,
            "yyyyMMddHHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal,
            out var parsed)
            ? new DateTimeOffset(parsed)
            : null;
    }
}
