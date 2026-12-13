using System.Text.Json;
using Aurex.SyncAgent.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Aurex.SyncAgent.Services;

public sealed class LocalStore(IOptions<AgentOptions> options, ILogger<LocalStore> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AgentOptions _options = options.Value;
    private readonly string _connectionString = BuildConnectionString(options.Value.DatabasePath);

    public async Task InitializeAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS members (
                id TEXT PRIMARY KEY,
                full_name TEXT NOT NULL,
                access_code TEXT NOT NULL UNIQUE,
                membership_status TEXT NOT NULL,
                expiry_date TEXT NULL,
                synced_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS processed_events (
                event_id TEXT PRIMARY KEY,
                processed_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS attendance_outbox (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                event_id TEXT NOT NULL UNIQUE,
                card_number TEXT NULL,
                member_id TEXT NULL,
                event_time TEXT NULL,
                direction TEXT NULL,
                payload TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0,
                next_attempt_at TEXT NOT NULL,
                last_error TEXT NULL,
                uploaded_at TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS processed_commands (
                command_id TEXT PRIMARY KEY,
                status TEXT NOT NULL,
                message TEXT NULL,
                processed_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS command_queue (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                command_type TEXT NOT NULL,
                card_number INTEGER NOT NULL,
                payload TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'Pending',
                retry_count INTEGER NOT NULL DEFAULT 0,
                next_attempt_at TEXT NOT NULL,
                last_error TEXT NULL,
                created_at TEXT NOT NULL,
                executed_at TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS command_queue_pending_idx
                ON command_queue(status, next_attempt_at);
            CREATE TABLE IF NOT EXISTS controller_cards (
                card_number INTEGER PRIMARY KEY,
                fingerprint TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS controller_status (
                serial TEXT PRIMARY KEY,
                firmware TEXT NULL,
                last_heartbeat TEXT NOT NULL,
                door_state TEXT NULL,
                online INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS agent_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS sync_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                action TEXT NOT NULL,
                result TEXT NOT NULL,
                message TEXT NULL,
                created_at TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync();
        await EnsureColumnAsync(connection, "attendance_outbox", "uploaded_at", "TEXT NULL");
        await EnsureColumnAsync(connection, "attendance_outbox", "card_number", "TEXT NULL");
        await EnsureColumnAsync(connection, "attendance_outbox", "member_id", "TEXT NULL");
        await EnsureColumnAsync(connection, "attendance_outbox", "event_time", "TEXT NULL");
        await EnsureColumnAsync(connection, "attendance_outbox", "direction", "TEXT NULL");
        await SaveSettingAsync(connection, "AgentId", _options.AgentId);
        await SaveSettingAsync(connection, "CloudUrl", _options.Cloud.BaseUrl);
        await SaveSettingAsync(connection, "ControllerUrl", _options.Controller.BaseUrl);
        await SaveSettingAsync(connection, "ControllerSerial", _options.Controller.Serial);
        logger.LogInformation("Local database ready at {DatabasePath}", _options.DatabasePath);
    }

    public async Task ReplaceMembersAsync(
        IReadOnlyList<CloudMember> members,
        bool queueControllerChanges,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();

        if (queueControllerChanges)
            await QueueCardChangesAsync(connection, transaction, members, cancellationToken);

        var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = "DELETE FROM members;";
        await clear.ExecuteNonQueryAsync(cancellationToken);

        foreach (var member in members.Where(member => !string.IsNullOrWhiteSpace(member.AccessCode)))
        {
            var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO members (id, full_name, access_code, membership_status, expiry_date, synced_at)
                VALUES ($id, $name, $code, $status, $expiry, $synced);
                """;
            insert.Parameters.AddWithValue("$id", member.Id);
            insert.Parameters.AddWithValue("$name", member.FullName);
            insert.Parameters.AddWithValue("$code", member.AccessCode!.Trim());
            insert.Parameters.AddWithValue("$status", member.MembershipStatus);
            insert.Parameters.AddWithValue("$expiry", member.ExpiryDate?.ToString("O") ?? (object)DBNull.Value);
            insert.Parameters.AddWithValue("$synced", DateTimeOffset.UtcNow.ToString("O"));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public Task<LocalMember?> FindMemberAsync(string credential, CancellationToken cancellationToken) =>
        FindMemberAsync("access_code", credential.Trim(), cancellationToken);

    public Task<LocalMember?> FindMemberByIdAsync(string memberId, CancellationToken cancellationToken) =>
        FindMemberAsync("id", memberId, cancellationToken);

    public async Task<CommandResult?> GetCommandResultAsync(string commandId, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT status, message FROM processed_commands WHERE command_id = $id;";
        command.Parameters.AddWithValue("$id", commandId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new CommandResult(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    public async Task SaveCommandResultAsync(
        string commandId,
        CommandResult result,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT OR REPLACE INTO processed_commands (command_id, status, message, processed_at)
            VALUES ($id, $status, $message, $at);
            """;
        command.Parameters.AddWithValue("$id", commandId);
        command.Parameters.AddWithValue("$status", result.Status);
        command.Parameters.AddWithValue("$message", result.Message ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TryMarkProcessedAsync(string eventId, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT OR IGNORE INTO processed_events (event_id, processed_at)
            VALUES ($id, $at);
            """;
        command.Parameters.AddWithValue("$id", eventId);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task EnqueueAttendanceAsync(
        string eventId,
        string cardNumber,
        string memberId,
        DateTimeOffset eventTime,
        string direction,
        string payload,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT OR IGNORE INTO attendance_outbox
                (event_id, card_number, member_id, event_time, direction, payload, next_attempt_at)
            VALUES ($eventId, $card, $member, $eventTime, $direction, $payload, $at);
            """;
        command.Parameters.AddWithValue("$eventId", eventId);
        command.Parameters.AddWithValue("$card", cardNumber);
        command.Parameters.AddWithValue("$member", memberId);
        command.Parameters.AddWithValue("$eventTime", eventTime.ToString("O"));
        command.Parameters.AddWithValue("$direction", direction);
        command.Parameters.AddWithValue("$payload", payload);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OutboxItem>> GetDueOutboxAsync(CancellationToken cancellationToken)
    {
        var results = new List<OutboxItem>();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, event_id, payload, attempts FROM attendance_outbox
            WHERE uploaded_at IS NULL AND next_attempt_at <= $now ORDER BY id LIMIT 100;
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new OutboxItem(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
        return results;
    }

    public Task CompleteOutboxAsync(long id, CancellationToken cancellationToken) =>
        ExecuteAsync(
            "UPDATE attendance_outbox SET uploaded_at = $value, last_error = NULL WHERE id = $id;",
            id,
            DateTimeOffset.UtcNow.ToString("O"),
            cancellationToken);

    public async Task FailOutboxAsync(OutboxItem item, string error, CancellationToken cancellationToken)
    {
        var delaySeconds = Math.Min(300, Math.Pow(2, Math.Min(item.Attempts + 1, 8)));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE attendance_outbox
            SET attempts = attempts + 1, next_attempt_at = $next, last_error = $error
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$next", DateTimeOffset.UtcNow.AddSeconds(delaySeconds).ToString("O"));
        command.Parameters.AddWithValue("$error", Truncate(error));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> CountOutboxAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM attendance_outbox WHERE uploaded_at IS NULL;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<object> GetAttendanceDiagnosticsAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var counts = connection.CreateCommand();
        counts.CommandText =
            """
            SELECT
                (SELECT COUNT(*) FROM attendance_outbox WHERE uploaded_at IS NULL),
                (SELECT COUNT(*) FROM attendance_outbox WHERE uploaded_at IS NOT NULL),
                (SELECT COUNT(*) FROM attendance_outbox WHERE uploaded_at IS NULL AND attempts > 0),
                (SELECT COUNT(*) FROM attendance_outbox WHERE uploaded_at IS NULL AND next_attempt_at <= $now);
            """;
        counts.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));

        await using var countsReader = await counts.ExecuteReaderAsync(cancellationToken);
        await countsReader.ReadAsync(cancellationToken);
        var pending = countsReader.GetInt32(0);
        var uploaded = countsReader.GetInt32(1);
        var failedPending = countsReader.GetInt32(2);
        var dueNow = countsReader.GetInt32(3);
        await countsReader.DisposeAsync();

        var recentPending = new List<object>();
        var pendingCommand = connection.CreateCommand();
        pendingCommand.CommandText =
            """
            SELECT id, event_id, card_number, member_id, event_time, direction, attempts,
                   next_attempt_at, last_error, payload
            FROM attendance_outbox
            WHERE uploaded_at IS NULL
            ORDER BY id DESC
            LIMIT 20;
            """;
        await using (var reader = await pendingCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                recentPending.Add(new
                {
                    id = reader.GetInt64(0),
                    event_id = reader.GetString(1),
                    card_number = reader.IsDBNull(2) ? null : reader.GetString(2),
                    member_id = reader.IsDBNull(3) ? null : reader.GetString(3),
                    event_time = reader.IsDBNull(4) ? null : reader.GetString(4),
                    direction = reader.IsDBNull(5) ? null : reader.GetString(5),
                    attempts = reader.GetInt32(6),
                    next_attempt_at = reader.GetString(7),
                    last_error = reader.IsDBNull(8) ? null : reader.GetString(8),
                    payload = TryParseJson(reader.GetString(9))
                });
            }
        }

        var recentLogs = new List<object>();
        var logCommand = connection.CreateCommand();
        logCommand.CommandText =
            """
            SELECT action, result, message, created_at
            FROM sync_log
            WHERE action IN ('AttendanceUpload', 'CloudSync')
            ORDER BY id DESC
            LIMIT 20;
            """;
        await using (var reader = await logCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                recentLogs.Add(new
                {
                    action = reader.GetString(0),
                    result = reader.GetString(1),
                    message = reader.IsDBNull(2) ? null : reader.GetString(2),
                    created_at = reader.GetString(3)
                });
            }
        }

        return new
        {
            pending,
            uploaded,
            failed_pending = failedPending,
            due_now = dueNow,
            recent_pending = recentPending,
            recent_logs = recentLogs
        };
    }

    public async Task<IReadOnlyList<ControllerCardCommand>> GetDueControllerCommandsAsync(
        CancellationToken cancellationToken)
    {
        var results = new List<ControllerCardCommand>();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, command_type, card_number, payload, retry_count
            FROM command_queue
            WHERE status = 'Pending' AND next_attempt_at <= $now
            ORDER BY id LIMIT 50;
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new ControllerCardCommand(
                reader.GetInt64(0),
                reader.GetString(1),
                checked((uint)reader.GetInt64(2)),
                reader.GetString(3),
                reader.GetInt32(4)));
        }
        return results;
    }

    public async Task CompleteControllerCommandAsync(
        ControllerCardCommand item,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE command_queue SET status = 'Completed', executed_at = $at, last_error = NULL
            WHERE id = $id;
            """;
        update.Parameters.AddWithValue("$id", item.Id);
        update.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await update.ExecuteNonQueryAsync(cancellationToken);

        var card = connection.CreateCommand();
        card.Transaction = transaction;
        if (item.CommandType == "DELETE_CARD")
        {
            card.CommandText = "DELETE FROM controller_cards WHERE card_number = $card;";
        }
        else
        {
            card.CommandText =
                """
                INSERT INTO controller_cards (card_number, fingerprint, updated_at)
                VALUES ($card, $fingerprint, $at)
                ON CONFLICT(card_number) DO UPDATE SET
                    fingerprint = excluded.fingerprint, updated_at = excluded.updated_at;
                """;
            card.Parameters.AddWithValue("$fingerprint", fingerprint);
            card.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        }
        card.Parameters.AddWithValue("$card", item.CardNumber);
        await card.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task FailControllerCommandAsync(
        ControllerCardCommand item,
        string error,
        CancellationToken cancellationToken)
    {
        var delaySeconds = Math.Min(300, Math.Pow(2, Math.Min(item.RetryCount + 1, 8)));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE command_queue SET retry_count = retry_count + 1,
                next_attempt_at = $next, last_error = $error
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$next", DateTimeOffset.UtcNow.AddSeconds(delaySeconds).ToString("O"));
        command.Parameters.AddWithValue("$error", Truncate(error));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateControllerStatusAsync(
        string serial,
        string? firmware,
        string? doorState,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO controller_status (serial, firmware, last_heartbeat, door_state, online)
            VALUES ($serial, $firmware, $heartbeat, $door, 1)
            ON CONFLICT(serial) DO UPDATE SET firmware = excluded.firmware,
                last_heartbeat = excluded.last_heartbeat,
                door_state = excluded.door_state, online = 1;
            """;
        command.Parameters.AddWithValue("$serial", serial);
        command.Parameters.AddWithValue("$firmware", firmware ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$heartbeat", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$door", doorState ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddSyncLogAsync(
        string action,
        string result,
        string? message,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO sync_log (action, result, message, created_at)
            VALUES ($action, $result, $message, $at);
            DELETE FROM sync_log WHERE id NOT IN (
                SELECT id FROM sync_log ORDER BY id DESC LIMIT 5000
            );
            """;
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$result", result);
        command.Parameters.AddWithValue("$message", message ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateSettingAsync(
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await SaveSettingAsync(connection, key, value);
    }

    public async Task<object> GetDiagnosticsAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var counts = connection.CreateCommand();
        counts.CommandText =
            """
            SELECT
                (SELECT COUNT(*) FROM members),
                (SELECT COUNT(*) FROM attendance_outbox WHERE uploaded_at IS NULL),
                (SELECT COUNT(*) FROM command_queue WHERE status = 'Pending');
            """;
        await using var reader = await counts.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var memberCount = reader.GetInt32(0);
        var pendingAttendance = reader.GetInt32(1);
        var pendingCommands = reader.GetInt32(2);
        await reader.DisposeAsync();

        var controller = connection.CreateCommand();
        controller.CommandText =
            """
            SELECT serial, firmware, last_heartbeat, door_state
            FROM controller_status ORDER BY last_heartbeat DESC LIMIT 1;
            """;
        await using var controllerReader = await controller.ExecuteReaderAsync(cancellationToken);
        string? serial = null;
        string? firmware = null;
        string? heartbeat = null;
        string? doorState = null;
        if (await controllerReader.ReadAsync(cancellationToken))
        {
            serial = controllerReader.GetString(0);
            firmware = controllerReader.IsDBNull(1) ? null : controllerReader.GetString(1);
            heartbeat = controllerReader.GetString(2);
            doorState = controllerReader.IsDBNull(3) ? null : controllerReader.GetString(3);
        }

        var online = DateTimeOffset.TryParse(heartbeat, out var lastHeartbeat) &&
                     lastHeartbeat >= DateTimeOffset.UtcNow.AddMinutes(-2);
        return new
        {
            database_path = _options.DatabasePath,
            agent = new
            {
                id = _options.AgentId,
                sync_interval_seconds = _options.SyncIntervalSeconds,
                cloud_enabled = _options.Cloud.Enabled,
                cloud_base_url = _options.Cloud.BaseUrl,
                controller_enabled = _options.Controller.Enabled,
                controller_base_url = _options.Controller.BaseUrl,
                controller_serial = _options.Controller.Serial
            },
            members = memberCount,
            pending_attendance = pendingAttendance,
            pending_commands = pendingCommands,
            controller = new
            {
                serial,
                firmware,
                last_heartbeat = heartbeat,
                door_state = doorState,
                online
            }
        };
    }

    private async Task<LocalMember?> FindMemberAsync(
        string column,
        string value,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT id, full_name, access_code, membership_status, expiry_date
            FROM members WHERE {column} = $value LIMIT 1;
            """;
        command.Parameters.AddWithValue("$value", value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new LocalMember(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : DateOnly.Parse(reader.GetString(4)));
    }

    private static async Task QueueCardChangesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<CloudMember> members,
        CancellationToken cancellationToken)
    {
        var known = new Dictionary<uint, string>();
        var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT card_number, fingerprint FROM controller_cards;";
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                known[checked((uint)reader.GetInt64(0))] = reader.GetString(1);
        }

        var desired = members
            .Where(member =>
                string.Equals(member.MembershipStatus, "Active", StringComparison.OrdinalIgnoreCase) &&
                (member.ExpiryDate is null || member.ExpiryDate >= DateOnly.FromDateTime(DateTime.Today)) &&
                uint.TryParse(member.AccessCode, out _))
            .Select(member => new ControllerCardPayload(
                uint.Parse(member.AccessCode!),
                member.FullName,
                member.ExpiryDate))
            .GroupBy(card => card.CardNumber)
            .Select(group => group.First())
            .ToDictionary(card => card.CardNumber);

        var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText =
            """
            UPDATE command_queue SET status = 'Superseded', executed_at = $at
            WHERE status = 'Pending' AND command_type IN ('ADD_CARD', 'UPDATE_CARD', 'DELETE_CARD');
            """;
        clear.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await clear.ExecuteNonQueryAsync(cancellationToken);

        foreach (var card in desired.Values)
        {
            var payload = JsonSerializer.Serialize(card, JsonOptions);
            if (!known.TryGetValue(card.CardNumber, out var fingerprint) || fingerprint != payload)
            {
                await InsertCardCommandAsync(
                    connection,
                    transaction,
                    known.ContainsKey(card.CardNumber) ? "UPDATE_CARD" : "ADD_CARD",
                    card.CardNumber,
                    payload,
                    cancellationToken);
            }
        }

        foreach (var cardNumber in known.Keys.Except(desired.Keys))
        {
            var payload = JsonSerializer.Serialize(
                new ControllerCardPayload(cardNumber, "", null),
                JsonOptions);
            await InsertCardCommandAsync(
                connection,
                transaction,
                "DELETE_CARD",
                cardNumber,
                payload,
                cancellationToken);
        }
    }

    private static async Task InsertCardCommandAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string type,
        uint cardNumber,
        string payload,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO command_queue
                (command_type, card_number, payload, next_attempt_at, created_at)
            VALUES ($type, $card, $payload, $at, $at);
            """;
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$card", cardNumber);
        command.Parameters.AddWithValue("$payload", payload);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task ExecuteAsync(string sql, long id, string? value, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        if (value is not null) command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string definition)
    {
        var query = connection.CreateCommand();
        query.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await query.ExecuteReaderAsync();
        var exists = false;
        while (await reader.ReadAsync())
            exists |= string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase);
        await reader.DisposeAsync();
        if (exists) return;
        var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync();
    }

    private static async Task SaveSettingAsync(SqliteConnection connection, string key, string value)
    {
        var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO agent_settings (key, value, updated_at) VALUES ($key, $value, $at)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static string BuildConnectionString(string configuredPath)
    {
        var expanded = Environment.ExpandEnvironmentVariables(configuredPath);
        var path = Path.IsPathRooted(expanded)
            ? expanded
            : Path.Combine(AppContext.BaseDirectory, expanded);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new SqliteConnectionStringBuilder { DataSource = path }.ToString();
    }

    private static object TryParseJson(string value)
    {
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(value);
        }
        catch
        {
            return value;
        }
    }

    private static string Truncate(string value) => value[..Math.Min(value.Length, 1000)];
}
