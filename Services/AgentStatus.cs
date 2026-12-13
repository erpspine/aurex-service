namespace Aurex.SyncAgent.Services;

public sealed class AgentStatus
{
    private readonly object _lock = new();
    private DateTimeOffset? _lastCloudSync;
    private string? _lastError;
    private LastAccessDecision? _lastAccessDecision;
    private long _allowed;
    private long _denied;

    public void RecordCloudSync()
    {
        lock (_lock)
        {
            _lastCloudSync = DateTimeOffset.UtcNow;
            _lastError = null;
        }
    }

    public void RecordError(Exception exception)
    {
        lock (_lock) _lastError = exception.Message;
    }

    public void RecordAccess(
        bool allowed,
        string credential,
        string reason,
        string? memberId = null,
        string? memberName = null)
    {
        if (allowed) Interlocked.Increment(ref _allowed);
        else Interlocked.Increment(ref _denied);

        lock (_lock)
        {
            _lastAccessDecision = new LastAccessDecision(
                DateTimeOffset.UtcNow,
                allowed,
                credential,
                reason,
                memberId,
                memberName);
        }
    }

    public object Snapshot()
    {
        lock (_lock)
        {
            return new
            {
                status = _lastError is null ? "healthy" : "degraded",
                last_cloud_sync = _lastCloudSync,
                last_error = _lastError,
                access_allowed = Interlocked.Read(ref _allowed),
                access_denied = Interlocked.Read(ref _denied),
                last_access = _lastAccessDecision
            };
        }
    }

    private sealed record LastAccessDecision(
        DateTimeOffset At,
        bool Allowed,
        string Credential,
        string Reason,
        string? MemberId,
        string? MemberName);
}
