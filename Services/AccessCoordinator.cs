using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Aurex.SyncAgent.Configuration;
using Microsoft.Extensions.Options;

namespace Aurex.SyncAgent.Services;

public sealed class AccessCoordinator(
    LocalStore store,
    AccessControllerClient controller,
    IOptions<AgentOptions> options,
    AgentStatus status,
    ILogger<AccessCoordinator> logger)
{
    private readonly AgentOptions _options = options.Value;

    public async Task<AccessResult> ProcessAsync(
        ScanRequest request,
        CancellationToken cancellationToken,
        bool gateAlreadyOpened = false)
    {
        if (string.IsNullOrWhiteSpace(request.Credential))
            return new(false, "Credential is required.");

        var eventId = NormalizeEventId(request.EventId);
        if (!await store.TryMarkProcessedAsync(eventId, cancellationToken))
            return new(false, "Event was already processed.");

        var member = await store.FindMemberAsync(request.Credential, cancellationToken);
        if (member is null)
            return Denied("Credential is not registered.", request.Credential);
        var isExit = string.Equals(request.Direction, "Out", StringComparison.OrdinalIgnoreCase);
        if (!gateAlreadyOpened && !isExit &&
            !string.Equals(member.MembershipStatus, "Active", StringComparison.OrdinalIgnoreCase))
            return Denied("Membership is not active.", request.Credential, member);
        if (!gateAlreadyOpened && !isExit &&
            member.ExpiryDate is { } expiry &&
            expiry < DateOnly.FromDateTime(DateTime.Now))
            return Denied("Membership has expired.", request.Credential, member);

        if (!gateAlreadyOpened)
            await controller.OpenGateAsync(member, request.Credential, cancellationToken);

        var occurredAt = request.OccurredAt ?? DateTimeOffset.UtcNow;
        var payload = JsonSerializer.Serialize(new
        {
            source_event_id = eventId,
            agent_id = _options.AgentId,
            member_id = member.Id,
            card_number = request.Credential,
            occurred_at = occurredAt,
            direction = isExit ? "Out" : "In",
            entry_method = "Turnstile",
            gym_zone = "Main Gym Floor",
            controller_serial = request.ControllerSerial,
            door = request.Door,
            reader = request.Reader,
            event_type = request.EventType,
            controller_allowed = request.ControllerAllowed
        });
        await store.EnqueueAttendanceAsync(
            eventId,
            request.Credential,
            member.Id,
            occurredAt,
            isExit ? "Out" : "In",
            payload,
            cancellationToken);
        status.RecordAccess(
            true,
            request.Credential,
            gateAlreadyOpened ? "Access was granted by the controller." : "Access granted.",
            member.Id,
            member.FullName);
        logger.LogInformation("Access granted to {MemberId} ({MemberName})", member.Id, member.FullName);
        return new(
            true,
            gateAlreadyOpened ? "Access was granted by the controller." : "Access granted.",
            member.Id,
            member.FullName);
    }

    private AccessResult Denied(string reason, string credential, LocalMember? member = null)
    {
        status.RecordAccess(
            false,
            credential,
            reason,
            member?.Id,
            member?.FullName);
        logger.LogWarning("Access denied: {Reason}; member {MemberId}", reason, member?.Id);
        return new(false, reason, member?.Id, member?.FullName);
    }

    private static string NormalizeEventId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Guid.NewGuid().ToString();
        if (Guid.TryParse(value, out var guid)) return guid.ToString();

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim()));
        Span<byte> guidBytes = stackalloc byte[16];
        bytes.AsSpan(0, 16).CopyTo(guidBytes);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0f) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3f) | 0x80);
        return new Guid(guidBytes).ToString();
    }
}
