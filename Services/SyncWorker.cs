using Aurex.SyncAgent.Configuration;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace Aurex.SyncAgent.Services;

public sealed class SyncWorker(
    CloudClient cloud,
    LocalStore store,
    AccessControllerClient controller,
    AgentStatus status,
    IOptions<AgentOptions> options,
    ILogger<SyncWorker> logger) : BackgroundService
{
    private readonly AgentOptions _options = options.Value;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private DateTimeOffset _nextCloudSync = DateTimeOffset.MinValue;
    // Gate polling never waits for membership downloads, attendance uploads
    // or the rest of the card synchronization backlog. A single remote loop
    // still handles commands sequentially; serialize physical controller writes
    // between the two loops, and release the lock before any cloud reporting.
    private readonly SemaphoreSlim _controllerWrites = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.WhenAll(PollRemoteCommandsAsync(stoppingToken), RunMaintenanceAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal service shutdown.
        }
    }

    private async Task PollRemoteCommandsAsync(CancellationToken stoppingToken)
    {
        if (!_options.Cloud.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessRemoteCommandsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                status.RecordError(exception);
                logger.LogError(exception, "Remote command polling failed");
            }
            await Task.Delay(TimeSpan.FromSeconds(_options.RemoteCommandPollSeconds), stoppingToken);
        }
    }

    private async Task RunMaintenanceAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (_options.Cloud.Enabled && DateTimeOffset.UtcNow >= _nextCloudSync)
            {
                try
                {
                    await SyncCloudAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    status.RecordError(exception);
                    logger.LogError(exception, "Cloud synchronization failed");
                    await TryLogAsync("CloudSync", "Failed", exception.Message, stoppingToken);
                }
                _nextCloudSync = DateTimeOffset.UtcNow.AddSeconds(_options.SyncIntervalSeconds);
            }
            if (controller.Enabled && _options.Controller.ManageCards)
            {
                try { await ProcessControllerCommandsAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    status.RecordError(exception);
                    logger.LogError(exception, "Controller card synchronization failed");
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(_options.ControllerPollSeconds), stoppingToken);
        }
    }

    private async Task WithControllerAsync(Func<Task> action, CancellationToken cancellationToken, DateTimeOffset? expiresAt = null)
    {
        await _controllerWrites.WaitAsync(cancellationToken);
        try
        {
            if (expiresAt is not null && expiresAt.Value <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Remote command has expired.");
            await action();
        }
        finally { _controllerWrites.Release(); }
    }

    private async Task ProcessControllerCommandsAsync(CancellationToken cancellationToken)
    {
        foreach (var item in await store.GetDueControllerCommandsAsync(cancellationToken))
        {
            try
            {
                var payload = JsonSerializer.Deserialize<ControllerCardPayload>(item.Payload, JsonOptions)
                    ?? throw new InvalidOperationException("Controller command payload is invalid.");
                if (item.CommandType is "ADD_CARD" or "UPDATE_CARD")
                    await WithControllerAsync(() => controller.AddOrUpdateCardAsync(payload, cancellationToken), cancellationToken);
                else if (item.CommandType == "DELETE_CARD")
                    await WithControllerAsync(() => controller.DeleteCardAsync(item.CardNumber, cancellationToken), cancellationToken);
                else
                    throw new InvalidOperationException($"Unsupported local command: {item.CommandType}");

                await store.CompleteControllerCommandAsync(item, item.Payload, cancellationToken);
                await TryLogAsync(
                    item.CommandType,
                    "Success",
                    $"Card {item.CardNumber} synchronized.",
                    cancellationToken);
                await TryReportCardSyncAsync(
                    item,
                    payload,
                    new CommandResult("Completed", $"Card {item.CardNumber} synchronized."),
                    cancellationToken);
            }
            catch (Exception exception)
            {
                await store.FailControllerCommandAsync(item, exception.Message, cancellationToken);
                await TryLogAsync(item.CommandType, "Failed", exception.Message, cancellationToken);
                await TryReportCardSyncAsync(
                    item,
                    TryDeserializeCardPayload(item.Payload),
                    new CommandResult("Failed", exception.Message),
                    cancellationToken);
                logger.LogWarning(
                    exception,
                    "Controller command {CommandType} for card {CardNumber} failed",
                    item.CommandType,
                    item.CardNumber);
            }
        }
    }

    private async Task TryReportCardSyncAsync(
        ControllerCardCommand item,
        ControllerCardPayload? payload,
        CommandResult result,
        CancellationToken cancellationToken)
    {
        if (!_options.Cloud.Enabled)
        {
            return;
        }

        try
        {
            await cloud.ReportCardSyncAsync(item, payload, result, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Card sync status for card {CardNumber} could not be reported to cloud",
                item.CardNumber);
            await TryLogAsync("CardStatusReport", "Failed", exception.Message, cancellationToken);
        }
    }

    private static ControllerCardPayload? TryDeserializeCardPayload(string payload)
    {
        try
        {
            return JsonSerializer.Deserialize<ControllerCardPayload>(payload, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private async Task ProcessRemoteCommandsAsync(CancellationToken cancellationToken)
    {
        foreach (var command in (await cloud.GetCommandsAsync(cancellationToken))
            .OrderBy(command => string.Equals(command.Type, "open_gate", StringComparison.OrdinalIgnoreCase)
                || string.Equals(command.Type, "open_exit", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            var result = await store.GetCommandResultAsync(command.Id, cancellationToken);
            if (result is null)
            {
                try
                {
                    if (command.ExpiresAt <= DateTimeOffset.UtcNow)
                        throw new InvalidOperationException("Remote command has expired.");
                    if (!controller.Enabled)
                        throw new InvalidOperationException("The access controller is disabled.");

                    if (string.Equals(command.Type, "open_gate", StringComparison.OrdinalIgnoreCase))
                    {
                        LocalMember? member = null;
                        if (!string.IsNullOrWhiteSpace(command.MemberId))
                        {
                            member = await store.FindMemberByIdAsync(command.MemberId, cancellationToken)
                                ?? throw new InvalidOperationException("Command member is not available locally.");
                        }

                        await WithControllerAsync(() => controller.OpenGateAsync(member, member?.AccessCode ?? "REMOTE", cancellationToken), cancellationToken, command.ExpiresAt);
                        result = new CommandResult("Completed", "Gate open request sent to the controller.");
                        await TryLogAsync("OPEN_DOOR", "Success", command.Id, cancellationToken);
                    }
                    else if (string.Equals(command.Type, "open_exit", StringComparison.OrdinalIgnoreCase))
                    {
                        await WithControllerAsync(() => controller.OpenExitGateAsync(cancellationToken), cancellationToken, command.ExpiresAt);
                        result = new CommandResult("Completed", "Exit open request accepted by the controller.");
                        await TryLogAsync("OPEN_EXIT", "Success", command.Id, cancellationToken);
                    }
                    else if (string.Equals(command.Type, "add_card", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!uint.TryParse(command.CardNumber, out var cardNumber))
                            throw new InvalidOperationException("Card number is required for add_card command.");

                        var payload = new ControllerCardPayload(
                            cardNumber,
                            string.IsNullOrWhiteSpace(command.MemberName) ? "Member" : command.MemberName,
                            command.ExpiryDate);

                        await WithControllerAsync(() => controller.AddOrUpdateCardAsync(payload, cancellationToken), cancellationToken);
                        result = new CommandResult("Completed", $"Card {cardNumber} synced to controller.");
                        await TryLogAsync("ADD_CARD", "Success", command.Id, cancellationToken);
                    }
                    else if (string.Equals(command.Type, "delete_card", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!uint.TryParse(command.CardNumber, out var cardNumber))
                            throw new InvalidOperationException("Card number is required for delete_card command.");

                        await WithControllerAsync(() => controller.DeleteCardAsync(cardNumber, cancellationToken), cancellationToken);
                        result = new CommandResult("Completed", $"Card {cardNumber} removed from controller.");
                        await TryLogAsync("DELETE_CARD", "Success", command.Id, cancellationToken);
                    }
                    else
                    {
                        throw new InvalidOperationException($"Unsupported command type: {command.Type}");
                    }
                }
                catch (Exception exception)
                {
                    result = new CommandResult("Failed", exception.Message);
                    await TryLogAsync("OPEN_DOOR", "Failed", exception.Message, cancellationToken);
                    logger.LogWarning(exception, "Remote command {CommandId} failed", command.Id);
                }

                await store.SaveCommandResultAsync(command.Id, result, cancellationToken);
            }

            await cloud.AcknowledgeCommandAsync(command.Id, result, cancellationToken);
        }
    }

    private async Task SyncCloudAsync(CancellationToken cancellationToken)
    {
        var snapshot = await cloud.GetMembersAsync(cancellationToken);
        await store.ReplaceMembersAsync(
            snapshot.Members,
            _options.Controller.ManageCards,
            cancellationToken);

        foreach (var item in await store.GetDueOutboxAsync(cancellationToken))
        {
            try
            {
                await cloud.UploadAttendanceAsync(item.Payload, cancellationToken);
                await store.CompleteOutboxAsync(item.Id, cancellationToken);
                await TryLogAsync("AttendanceUpload", "Success", item.EventId, cancellationToken);
            }
            catch (Exception exception)
            {
                await store.FailOutboxAsync(item, exception.Message, cancellationToken);
                await TryLogAsync("AttendanceUpload", "Failed", exception.Message, cancellationToken);
                logger.LogWarning(exception, "Attendance event {EventId} could not be uploaded", item.EventId);
            }
        }

        status.RecordCloudSync();
        await store.UpdateSettingAsync(
            "LastCloudSync",
            DateTimeOffset.UtcNow.ToString("O"),
            cancellationToken);
        await TryLogAsync(
            "MemberSync",
            "Success",
            $"{snapshot.Members.Count} members downloaded.",
            cancellationToken);
        logger.LogInformation(
            "Cloud sync complete: {Members} members, {Pending} pending attendance events",
            snapshot.Members.Count,
            await store.CountOutboxAsync(cancellationToken));
    }

    private async Task TryLogAsync(
        string action,
        string result,
        string? message,
        CancellationToken cancellationToken)
    {
        try
        {
            await store.AddSyncLogAsync(action, result, message, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Could not write local sync log");
        }
    }
}
