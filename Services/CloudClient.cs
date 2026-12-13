using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Aurex.SyncAgent.Configuration;
using Microsoft.Extensions.Options;

namespace Aurex.SyncAgent.Services;

public sealed class CloudClient(
    IHttpClientFactory httpClientFactory,
    IOptions<AgentOptions> options)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AgentOptions _options = options.Value;

    public async Task<MemberSnapshot> GetMembersAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, "sync/members");
        using var response = await httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<MemberSnapshot>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Cloud returned an empty member snapshot.");
    }

    public async Task UploadAttendanceAsync(string payload, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, "sync/attendance");
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task ReportCardSyncAsync(
        ControllerCardCommand command,
        ControllerCardPayload? payload,
        CommandResult result,
        CancellationToken cancellationToken)
    {
        if (!_options.Cloud.Enabled)
        {
            return;
        }

        using var request = CreateRequest(HttpMethod.Post, "sync/cards/status");
        request.Content = JsonContent.Create(new
        {
            agent_id = _options.AgentId,
            card_number = command.CardNumber.ToString(),
            member_name = payload?.MemberName,
            expiry_date = payload?.ExpiryDate,
            status = result.Status,
            message = result.Message,
            command_type = command.CommandType
        });
        using var response = await httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<IReadOnlyList<RemoteCommand>> GetCommandsAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, "sync/commands");
        using var response = await httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<RemoteCommands>(JsonOptions, cancellationToken);
        return body?.Commands ?? [];
    }

    public async Task AcknowledgeCommandAsync(
        string commandId,
        CommandResult result,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, $"sync/commands/{commandId}/ack");
        request.Content = JsonContent.Create(new
        {
            status = result.Status,
            message = result.Message
        });
        using var response = await httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var baseUri = new Uri(_options.Cloud.BaseUrl.TrimEnd('/') + "/");
        var request = new HttpRequestMessage(method, new Uri(baseUri, path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.Cloud.Token);
        request.Headers.Add("X-Aurex-Agent", _options.AgentId);
        return request;
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (body.Length > 1000)
        {
            body = body[..1000];
        }

        throw new HttpRequestException(
            $"Cloud returned {(int)response.StatusCode} {response.ReasonPhrase}: {body}",
            null,
            response.StatusCode);
    }
}
