using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MbdGitTool.Core.Contracts;

namespace MbdGitTool.Host.Services;

public sealed record NotificationDraft(
    string Type, string Level, string Title, string Detail, string? DedupKey, string? OccurredAt = null);

public sealed class NotificationStore
{
    private sealed record PendingNotification(NotificationDraft Draft, string CreatedAt);

    private readonly AuditDatabase _database;
    private readonly object _sync = new();
    private readonly string _pendingPath;

    public NotificationStore(AuditDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _pendingPath = database.FilePath + ".notifications.pending.jsonl";
    }

    public bool Add(NotificationDraft draft)
    {
        Validate(draft);
        var persistentDraft = draft.DedupKey is null
            ? draft with { DedupKey = $"notification:{Guid.NewGuid():N}" }
            : draft;
        var persistent = new PendingNotification(persistentDraft, ResolveTimestamp(draft.OccurredAt));
        lock (_sync)
        {
            try
            {
                FlushPending();
                return AddToDatabase(persistent);
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
                AppendPending(persistent);
                HostLog.Warn($"通知数据库暂不可写（{ex.GetType().Name}），已写入待恢复队列");
                return true;
            }
        }
    }

    private static void Validate(NotificationDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.Type);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.Title);
        ArgumentNullException.ThrowIfNull(draft.Detail);
        if (draft.Level is not ("info" or "warn" or "err"))
            throw new ArgumentException("通知级别无效", nameof(draft));
    }

    private static string ResolveTimestamp(string? occurredAt)
    {
        if (occurredAt is null)
            return DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        if (!DateTimeOffset.TryParse(occurredAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var timestamp))
            throw new InvalidDataException("通知发生时间无效");
        return timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }

    private bool AddToDatabase(PendingNotification notification)
    {
        var draft = notification.Draft;
        EnsureAvailable();
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        if (draft.DedupKey is not null)
        {
            using var seen = connection.CreateCommand();
            seen.Transaction = transaction;
            seen.CommandText = "INSERT OR IGNORE INTO notification_seen(event_key) VALUES ($eventKey);";
            seen.Parameters.AddWithValue("$eventKey", draft.DedupKey);
            if (seen.ExecuteNonQuery() == 0)
            {
                transaction.Commit();
                return false;
            }
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO notification(type, level, title, detail, created_at, dedup_key)
            VALUES ($type, $level, $title, $detail, $createdAt, $dedupKey)
            ON CONFLICT(dedup_key) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$type", draft.Type);
        command.Parameters.AddWithValue("$level", draft.Level);
        command.Parameters.AddWithValue("$title", draft.Title);
        command.Parameters.AddWithValue("$detail", draft.Detail);
        command.Parameters.AddWithValue("$createdAt", notification.CreatedAt);
        command.Parameters.AddWithValue("$dedupKey", (object?)draft.DedupKey ?? DBNull.Value);
        var added = command.ExecuteNonQuery() == 1;
        transaction.Commit();
        return added;
    }

    public NotificationPageDto GetPage(int limit, int offset)
    {
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));

        lock (_sync)
        {
            FlushPending();
            EnsureAvailable();
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            int total;
            int unread;
            using (var counts = connection.CreateCommand())
            {
                counts.Transaction = transaction;
                counts.CommandText = "SELECT COUNT(*), COUNT(*) FILTER (WHERE is_read = 0) FROM notification;";
                using var reader = counts.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException("无法读取通知统计");
                total = reader.GetInt32(0);
                unread = reader.GetInt32(1);
            }

            var items = new List<NotificationDto>();
            using (var query = connection.CreateCommand())
            {
                query.Transaction = transaction;
                query.CommandText = """
                    SELECT id, type, level, title, detail, created_at, is_read
                    FROM notification ORDER BY id DESC LIMIT $limit OFFSET $offset;
                    """;
                query.Parameters.AddWithValue("$limit", limit);
                query.Parameters.AddWithValue("$offset", offset);
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    items.Add(new NotificationDto(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                        reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6) != 0));
                }
            }
            transaction.Commit();
            return new NotificationPageDto(items, total, unread);
        }
    }

    public bool MarkRead(long id)
    {
        lock (_sync)
        {
            FlushPending();
            EnsureAvailable();
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE notification SET is_read = 1 WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteNonQuery() == 1;
        }
    }

    public int MarkAllRead() => Execute("UPDATE notification SET is_read = 1 WHERE is_read = 0;");

    public int Clear() => Execute("DELETE FROM notification;");

    private int Execute(string sql)
    {
        lock (_sync)
        {
            FlushPending();
            EnsureAvailable();
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteNonQuery();
        }
    }

    private void AppendPending(PendingNotification notification)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_pendingPath)!);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(notification) + "\n");
        using var stream = new FileStream(_pendingPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private void FlushPending()
    {
        if (!File.Exists(_pendingPath)) return;
        foreach (var line in File.ReadLines(_pendingPath))
        {
            PendingNotification notification;
            try
            {
                notification = JsonSerializer.Deserialize<PendingNotification>(line)
                    ?? throw new InvalidDataException("待恢复通知为空");
                Validate(notification.Draft);
                if (notification.Draft.DedupKey is null
                    || !DateTimeOffset.TryParse(notification.CreatedAt, CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out _))
                    throw new InvalidDataException("待恢复通知缺少有效的事件标识或时间");
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                throw new InvalidDataException("待恢复通知格式无效", ex);
            }
            AddToDatabase(notification);
        }
        File.Delete(_pendingPath);
    }

    private void EnsureAvailable()
    {
        if (!_database.Available && !_database.TryInitializeWithoutQuarantine())
            throw new InvalidOperationException("通知数据库不可用");
    }
}
