using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Reminders.Core;

namespace Reminders.Infrastructure;

public sealed class SqliteReminderRepository(string path) : IReminderRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new();
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path,
        ForeignKeys = true,
        Pooling = false
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA busy_timeout=5000;
            CREATE TABLE IF NOT EXISTS reminder_lists(
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                color TEXT,
                count INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS reminders(
                id TEXT PRIMARY KEY,
                list_id TEXT NOT NULL,
                title TEXT NOT NULL,
                notes TEXT NOT NULL,
                completed INTEGER NOT NULL,
                due_utc TEXT,
                all_day INTEGER NOT NULL,
                time_zone TEXT,
                priority INTEGER NOT NULL,
                flagged INTEGER NOT NULL,
                remote_tag TEXT,
                deleted INTEGER NOT NULL,
                unsupported INTEGER NOT NULL,
                modified_utc TEXT,
                is_pending INTEGER NOT NULL DEFAULT 0,
                has_conflict INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS reminders_list_idx ON reminders(list_id);
            CREATE TABLE IF NOT EXISTS pending_mutations(
                id TEXT PRIMARY KEY,
                kind TEXT NOT NULL,
                reminder_id TEXT NOT NULL,
                payload TEXT NOT NULL,
                expected_remote_tag TEXT,
                state TEXT NOT NULL,
                error TEXT,
                created_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS notification_state(
                reminder_id TEXT NOT NULL,
                due_utc TEXT NOT NULL,
                notified_utc TEXT NOT NULL,
                PRIMARY KEY(reminder_id, due_utc)
            );
            CREATE TABLE IF NOT EXISTS sync_state(
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ReminderList>> GetListsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT id,title,color,count FROM reminder_lists ORDER BY title";
        var result = new List<ReminderList>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new ReminderList(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt32(3)));
        }
        return result;
    }

    public async Task<IReadOnlyList<ReminderItem>> GetRemindersAsync(
        string? listId = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id,list_id,title,notes,completed,due_utc,all_day,time_zone,priority," +
            "flagged,remote_tag,deleted,unsupported,modified_utc,is_pending,has_conflict " +
            "FROM reminders WHERE deleted=0" +
            (listId is null ? "" : " AND list_id=$listId") +
            " ORDER BY completed,title COLLATE NOCASE";
        if (listId is not null)
        {
            command.Parameters.AddWithValue("$listId", listId);
        }
        return await ReadRemindersAsync(command, cancellationToken);
    }

    public async Task<ReminderItem?> GetReminderAsync(
        string reminderId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id,list_id,title,notes,completed,due_utc,all_day,time_zone,priority," +
            "flagged,remote_tag,deleted,unsupported,modified_utc,is_pending,has_conflict " +
            "FROM reminders WHERE id=$id";
        command.Parameters.AddWithValue("$id", reminderId);
        var values = await ReadRemindersAsync(command, cancellationToken);
        return values.FirstOrDefault();
    }

    public async Task ReplaceSnapshotAsync(
        ReminderSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var pendingCommand = connection.CreateCommand();
            pendingCommand.Transaction = transaction;
            pendingCommand.CommandText = "SELECT reminder_id FROM pending_mutations";
            var pending = new HashSet<string>(StringComparer.Ordinal);
            await using (var reader = await pendingCommand.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    pending.Add(reader.GetString(0));
                }
            }

            var lists = connection.CreateCommand();
            lists.Transaction = transaction;
            lists.CommandText = "DELETE FROM reminder_lists";
            await lists.ExecuteNonQueryAsync(cancellationToken);
            foreach (var list in snapshot.Lists)
            {
                var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText =
                    "INSERT INTO reminder_lists(id,title,color,count) VALUES($id,$title,$color,$count)";
                insert.Parameters.AddWithValue("$id", list.Id);
                insert.Parameters.AddWithValue("$title", list.Title);
                insert.Parameters.AddWithValue("$color", (object?)list.Color ?? DBNull.Value);
                insert.Parameters.AddWithValue("$count", list.Count);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            var remoteIds = snapshot.Reminders.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var storedIds = new List<string>();
            var read = connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT id FROM reminders";
            await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    storedIds.Add(reader.GetString(0));
                }
            }
            foreach (var staleId in storedIds.Where(id => !remoteIds.Contains(id) && !pending.Contains(id)))
            {
                var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM reminders WHERE id=$id";
                delete.Parameters.AddWithValue("$id", staleId);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var reminder in snapshot.Reminders)
            {
                if (!pending.Contains(reminder.Id))
                {
                    await UpsertReminderAsync(connection, transaction, reminder, false, cancellationToken);
                }
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task ReplaceReminderAsync(
        ReminderItem reminder,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await UpsertReminderAsync(connection, null, reminder, false, cancellationToken);
    }

    public async Task RemoveReminderAsync(
        string reminderId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM reminders WHERE id=$id";
        command.Parameters.AddWithValue("$id", reminderId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PendingMutation>> GetPendingMutationsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id,kind,reminder_id,payload,expected_remote_tag,state,error,created_utc " +
            "FROM pending_mutations ORDER BY created_utc";
        var result = new List<PendingMutation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var payload = JsonSerializer.Deserialize<ReminderItem>(
                reader.GetString(3), JsonOptions)
                ?? throw new InvalidDataException("A queued reminder mutation is invalid.");
            result.Add(new PendingMutation(
                reader.GetString(0),
                Enum.Parse<MutationKind>(reader.GetString(1)),
                reader.GetString(2),
                payload,
                reader.IsDBNull(4) ? null : reader.GetString(4),
                Enum.Parse<MutationState>(reader.GetString(5)),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture)));
        }
        return result;
    }

    public async Task EnqueueAsync(
        PendingMutation mutation,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var existingCmd = connection.CreateCommand();
        existingCmd.Transaction = transaction;
        existingCmd.CommandText =
            "SELECT id, kind, expected_remote_tag FROM pending_mutations WHERE reminder_id=$reminderId AND state='Pending' ORDER BY created_utc DESC LIMIT 1";
        existingCmd.Parameters.AddWithValue("$reminderId", mutation.ReminderId);
        string? existingId = null;
        MutationKind? existingKind = null;
        string? existingTag = null;
        await using (var reader = await existingCmd.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                existingId = reader.GetString(0);
                existingKind = Enum.Parse<MutationKind>(reader.GetString(1));
                existingTag = reader.IsDBNull(2) ? null : reader.GetString(2);
            }
        }

        if (existingId is not null && existingKind == MutationKind.Create && mutation.Kind == MutationKind.Delete)
        {
            var delMut = connection.CreateCommand();
            delMut.Transaction = transaction;
            delMut.CommandText = "DELETE FROM pending_mutations WHERE id=$id";
            delMut.Parameters.AddWithValue("$id", existingId);
            await delMut.ExecuteNonQueryAsync(cancellationToken);

            var delRem = connection.CreateCommand();
            delRem.Transaction = transaction;
            delRem.CommandText = "DELETE FROM reminders WHERE id=$id";
            delRem.Parameters.AddWithValue("$id", mutation.ReminderId);
            await delRem.ExecuteNonQueryAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return;
        }

        if (existingId is not null && mutation.State == MutationState.Pending)
        {
            var mergedKind = existingKind == MutationKind.Create
                ? MutationKind.Create
                : mutation.Kind;
            var mergedTag = existingKind == MutationKind.Create
                ? null
                : (existingTag ?? mutation.ExpectedRemoteTag);
            var updateCmd = connection.CreateCommand();
            updateCmd.Transaction = transaction;
            updateCmd.CommandText = """
                UPDATE pending_mutations
                SET kind=$kind, payload=$payload, expected_remote_tag=$tag, state=$state, error=$error
                WHERE id=$id;
                """;
            updateCmd.Parameters.AddWithValue("$id", existingId);
            updateCmd.Parameters.AddWithValue("$kind", mergedKind.ToString());
            updateCmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(mutation.Payload, JsonOptions));
            updateCmd.Parameters.AddWithValue("$tag", (object?)mergedTag ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("$state", mutation.State.ToString());
            updateCmd.Parameters.AddWithValue("$error", (object?)mutation.Error ?? DBNull.Value);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO pending_mutations
                    (id,kind,reminder_id,payload,expected_remote_tag,state,error,created_utc)
                VALUES($id,$kind,$reminderId,$payload,$tag,$state,$error,$created);
                """;
            command.Parameters.AddWithValue("$id", mutation.Id);
            command.Parameters.AddWithValue("$kind", mutation.Kind.ToString());
            command.Parameters.AddWithValue("$reminderId", mutation.ReminderId);
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(mutation.Payload, JsonOptions));
            command.Parameters.AddWithValue("$tag", (object?)mutation.ExpectedRemoteTag ?? DBNull.Value);
            command.Parameters.AddWithValue("$state", mutation.State.ToString());
            command.Parameters.AddWithValue("$error", (object?)mutation.Error ?? DBNull.Value);
            command.Parameters.AddWithValue("$created", mutation.CreatedUtc.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var local = mutation.Payload.Copy();
        local.Deleted = local.Deleted || mutation.Kind == MutationKind.Delete;
        local.IsPending = true;
        local.HasConflict = mutation.State == MutationState.Conflict;
        await UpsertReminderAsync(connection, transaction, local, true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RemoveMutationAsync(
        string mutationId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM pending_mutations WHERE id=$id";
        command.Parameters.AddWithValue("$id", mutationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateMutationStateAsync(
        string mutationId,
        MutationState state,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            "UPDATE pending_mutations SET state=$state,error=$error WHERE id=$id";
        update.Parameters.AddWithValue("$state", state.ToString());
        update.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        update.Parameters.AddWithValue("$id", mutationId);
        await update.ExecuteNonQueryAsync(cancellationToken);

        var reminder = connection.CreateCommand();
        reminder.Transaction = transaction;
        reminder.CommandText = """
            UPDATE reminders SET has_conflict=$conflict
            WHERE id=(SELECT reminder_id FROM pending_mutations WHERE id=$id)
            """;
        reminder.Parameters.AddWithValue("$conflict", state == MutationState.Conflict ? 1 : 0);
        reminder.Parameters.AddWithValue("$id", mutationId);
        await reminder.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> WasNotifiedAsync(
        string reminderId,
        DateTimeOffset dueUtc,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            "SELECT 1 FROM notification_state WHERE reminder_id=$id AND due_utc=$due";
        command.Parameters.AddWithValue("$id", reminderId);
        command.Parameters.AddWithValue("$due", dueUtc.ToUniversalTime().ToString("O"));
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task MarkNotifiedAsync(
        string reminderId,
        DateTimeOffset dueUtc,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            "INSERT OR IGNORE INTO notification_state VALUES($id,$due,$now)";
        command.Parameters.AddWithValue("$id", reminderId);
        command.Parameters.AddWithValue("$due", dueUtc.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> GetStateAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM sync_state WHERE key=$key";
        command.Parameters.AddWithValue("$key", key);
        return (await command.ExecuteScalarAsync(cancellationToken)) as string;
    }

    public async Task SetStateAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO sync_state(key,value) VALUES($key,$value) " +
            "ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task<List<ReminderItem>> ReadRemindersAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var result = new List<ReminderItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new ReminderItem
            {
                Id = reader.GetString(0),
                ListId = reader.GetString(1),
                Title = reader.GetString(2),
                Notes = reader.GetString(3),
                Completed = reader.GetInt64(4) != 0,
                DueUtc = reader.IsDBNull(5)
                    ? null
                    : DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                AllDay = reader.GetInt64(6) != 0,
                TimeZone = reader.IsDBNull(7) ? null : reader.GetString(7),
                Priority = reader.GetInt32(8),
                Flagged = reader.GetInt64(9) != 0,
                RemoteTag = reader.IsDBNull(10) ? null : reader.GetString(10),
                Deleted = reader.GetInt64(11) != 0,
                Unsupported = reader.GetInt64(12) != 0,
                ModifiedUtc = reader.IsDBNull(13)
                    ? null
                    : DateTimeOffset.Parse(reader.GetString(13), CultureInfo.InvariantCulture),
                IsPending = reader.GetInt64(14) != 0,
                HasConflict = reader.GetInt64(15) != 0
            });
        }
        return result;
    }

    private static async Task UpsertReminderAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        ReminderItem reminder,
        bool pending,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO reminders(
                id,list_id,title,notes,completed,due_utc,all_day,time_zone,priority,
                flagged,remote_tag,deleted,unsupported,modified_utc,is_pending,has_conflict)
            VALUES(
                $id,$listId,$title,$notes,$completed,$due,$allDay,$timeZone,$priority,
                $flagged,$tag,$deleted,$unsupported,$modified,$pending,$conflict)
            ON CONFLICT(id) DO UPDATE SET
                list_id=excluded.list_id,
                title=excluded.title,
                notes=excluded.notes,
                completed=excluded.completed,
                due_utc=excluded.due_utc,
                all_day=excluded.all_day,
                time_zone=excluded.time_zone,
                priority=excluded.priority,
                flagged=excluded.flagged,
                remote_tag=excluded.remote_tag,
                deleted=excluded.deleted,
                unsupported=excluded.unsupported,
                modified_utc=excluded.modified_utc,
                is_pending=excluded.is_pending,
                has_conflict=excluded.has_conflict;
            """;
        command.Parameters.AddWithValue("$id", reminder.Id);
        command.Parameters.AddWithValue("$listId", reminder.ListId);
        command.Parameters.AddWithValue("$title", reminder.Title);
        command.Parameters.AddWithValue("$notes", reminder.Notes);
        command.Parameters.AddWithValue("$completed", reminder.Completed ? 1 : 0);
        command.Parameters.AddWithValue(
            "$due", reminder.DueUtc?.ToUniversalTime().ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$allDay", reminder.AllDay ? 1 : 0);
        command.Parameters.AddWithValue("$timeZone", (object?)reminder.TimeZone ?? DBNull.Value);
        command.Parameters.AddWithValue("$priority", reminder.Priority);
        command.Parameters.AddWithValue("$flagged", reminder.Flagged ? 1 : 0);
        command.Parameters.AddWithValue("$tag", (object?)reminder.RemoteTag ?? DBNull.Value);
        command.Parameters.AddWithValue("$deleted", reminder.Deleted ? 1 : 0);
        command.Parameters.AddWithValue("$unsupported", reminder.Unsupported ? 1 : 0);
        command.Parameters.AddWithValue(
            "$modified",
            reminder.ModifiedUtc?.ToUniversalTime().ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$pending", pending ? 1 : 0);
        command.Parameters.AddWithValue("$conflict", reminder.HasConflict ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
