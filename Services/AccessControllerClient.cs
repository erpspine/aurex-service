using System.Net.Http.Headers;
using System.Net;
using System.Text;
using System.Text.Json;
using Aurex.SyncAgent.Configuration;
using Microsoft.Extensions.Options;

namespace Aurex.SyncAgent.Services;

public sealed class AccessControllerClient(
    IHttpClientFactory httpClientFactory,
    IOptions<AgentOptions> options,
    ILogger<AccessControllerClient> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };
    private static readonly JsonSerializerOptions ControllerRequestJsonOptions = new()
    {
        PropertyNamingPolicy = null,
        DictionaryKeyPolicy = null,
        WriteIndented = false,
    };
    private readonly ControllerOptions _options = options.Value.Controller;
    private int _sequence = Environment.TickCount & int.MaxValue;

    public bool Enabled => _options.Enabled;

    public async Task OpenGateAsync(
        LocalMember? member,
        string credential,
        CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            logger.LogDebug("Controller disabled; OpenDoor was not sent");
            return;
        }

        await SendCommandAsync("OpenDoor", new
        {
            Door = _options.Door,
            Open = 1
        }, cancellationToken);

        logger.LogInformation(
            "ZOJE OpenDoor accepted for door {Door}, member {MemberId}, credential {Credential}",
            _options.Door,
            member?.Id,
            credential);
    }

    public async Task OpenExitGateAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
            throw new InvalidOperationException("The access controller is disabled.");
        if (_options.ExitDoor is not int door || door < 0 || door > 3 || door == _options.Door)
            throw new InvalidOperationException("A distinct verified exit channel has not been configured.");

        await SendCommandAsync("OpenDoor", new { Door = door, Open = 1 }, cancellationToken);
        logger.LogInformation("ZOJE exit OpenDoor accepted for door {Door}", door);
    }

    public async Task<JsonElement> GetStatusAsync(CancellationToken cancellationToken) =>
        await SendCommandAsync("GetStatus", new { }, cancellationToken);

    public async Task<bool> CardExistsAsync(uint cardNumber, CancellationToken cancellationToken)
    {
        var response = await SendRawCommandAsync("SearchCard", new
        {
            Card = cardNumber
        }, cancellationToken);
        var code = ResponseCode(response);

        if (code == 0)
        {
            return true;
        }

        // Protocol code 7 means "No data found".
        if (code == 7)
        {
            return false;
        }

        throw new InvalidOperationException(
            $"ZOJE SearchCard failed with code {code}: {response.Message ?? "unknown error"}");
    }

    public async Task AddOrUpdateCardAsync(
        ControllerCardPayload card,
        CancellationToken cancellationToken)
    {
        var cardAlreadyExists = await CardExistsAsync(card.CardNumber, cancellationToken);
        if (cardAlreadyExists)
        {
            logger.LogInformation(
                "Card {CardNumber} already exists on controller; updating assignment for {MemberName}",
                card.CardNumber,
                card.MemberName);
        }

        try
        {
            await SendAddCardAsync(card, cancellationToken);
        }
        catch (InvalidOperationException exception) when (cardAlreadyExists)
        {
            logger.LogWarning(
                exception,
                "AddCard was rejected for existing card {CardNumber}; replacing the controller card record",
                card.CardNumber);
            await DeleteCardAsync(card.CardNumber, cancellationToken);
            await SendAddCardAsync(card, cancellationToken);
        }
    }

    private async Task SendAddCardAsync(
        ControllerCardPayload card,
        CancellationToken cancellationToken)
    {
        var end = card.ExpiryDate?.ToDateTime(TimeOnly.MaxValue) ??
                  new DateTime(2099, 12, 31, 23, 59, 0);
        await SendCommandAsync("AddCard", new
        {
            Card = card.CardNumber,
            TZ1 = _options.Door == 0 ? 1 : 0,
            TZ2 = _options.Door == 1 ? 1 : 0,
            TZ3 = _options.Door == 2 ? 1 : 0,
            TZ4 = _options.Door == 3 ? 1 : 0,
            BeginTime = DateTime.Now.AddDays(-1).ToString("yyMMddHHmm"),
            EndTime = end.ToString("yyMMddHHmm"),
            Name = card.MemberName,
            Status = 1
        }, cancellationToken);
    }

    public Task DeleteCardAsync(uint cardNumber, CancellationToken cancellationToken) =>
        SendCommandAsync("DeleteCard", new { Card = cardNumber }, cancellationToken);

    private async Task<JsonElement> SendCommandAsync(
        string method,
        object data,
        CancellationToken cancellationToken)
    {
        var body = await SendRawCommandAsync(method, data, cancellationToken);
        var code = ResponseCode(body);
        if (code != 0)
        {
            throw new InvalidOperationException(
                $"ZOJE {method} failed with code {code}: {body.Message ?? "unknown error"}");
        }

        return body.Data;
    }

    private async Task<ZojeResponse> SendRawCommandAsync(
        string method,
        object data,
        CancellationToken cancellationToken)
    {
        var sequence = unchecked((uint)Interlocked.Increment(ref _sequence));
        var baseUri = new Uri(_options.BaseUrl.TrimEnd('/') + "/");
        var path = $"{_options.ApiPath.TrimStart('/')}?ApiKey={Uri.EscapeDataString(_options.ApiKey)}";
        var payload = JsonSerializer.Serialize(new
        {
            id = sequence,
            version = "1.0",
            taskNo = sequence,
            method,
            data
        }, ControllerRequestJsonOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, path))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        // Some controller firmware versions close HTTP/2 responses unexpectedly.
        request.Version = HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        request.Headers.ExpectContinue = false;
        request.Headers.ConnectionClose = true;
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrWhiteSpace(_options.BasicUsername))
        {
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                $"{_options.BasicUsername}:{_options.BasicPassword}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        using var response = await httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ZojeResponse>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("The controller returned an empty response.");
    }

    private static int ResponseCode(ZojeResponse response) => response.Code.ValueKind switch
    {
        JsonValueKind.Number when response.Code.TryGetInt32(out var number) => number,
        JsonValueKind.String when int.TryParse(response.Code.GetString(), out var number) => number,
        _ => -1
    };
}
