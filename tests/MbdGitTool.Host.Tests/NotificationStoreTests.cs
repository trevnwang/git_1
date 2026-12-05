using System;
using System.IO;
using Microsoft.Data.Sqlite;
using MbdGitTool.Host.Services;
using Xunit;

namespace MbdGitTool.Host.Tests;

public sealed class NotificationStoreTests
{
    [Fact]
    public void Notifications_SurviveReopenAndCanBeReadAndCleared()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "notifications.db");
        var database = new AuditDatabase(path);
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);

        Assert.True(store.Add(new NotificationDraft("任务", "info", "批量完成", "成功 4", "job:1")));
        Assert.True(store.Add(new NotificationDraft("远端", "err", "同步失败", "请检查连接", "sync:1")));
        var firstPage = store.GetPage(20, 0);
        Assert.Equal(2, firstPage.Total);
        Assert.Equal(2, firstPage.Unread);
        Assert.Equal("同步失败", firstPage.Items[0].Title);
        Assert.True(store.MarkRead(firstPage.Items[0].Id));

        var reopenedDatabase = new AuditDatabase(path);
        Assert.True(reopenedDatabase.Initialize());
        var reopened = new NotificationStore(reopenedDatabase);
        var persisted = reopened.GetPage(20, 0);
        Assert.Equal(2, persisted.Total);
        Assert.Equal(1, persisted.Unread);
        Assert.True(persisted.Items[0].Read);
        Assert.False(persisted.Items[1].Read);
        Assert.Equal(1, reopened.MarkAllRead());
        Assert.Equal(0, reopened.GetPage(20, 0).Unread);
        Assert.Equal(2, reopened.Clear());
        Assert.Empty(reopened.GetPage(20, 0).Items);
    }

    [Fact]
    public void Notifications_DuplicateSourceEventIsStoredOnceAcrossReopen()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "notifications.db");
        var database = new AuditDatabase(path);
        Assert.True(database.Initialize());
        var draft = new NotificationDraft("任务", "warn", "部分失败", "失败 1", "job:partial:42");
        Assert.True(new NotificationStore(database).Add(draft));

        var reopenedDatabase = new AuditDatabase(path);
        Assert.True(reopenedDatabase.Initialize());
        var reopened = new NotificationStore(reopenedDatabase);
        Assert.False(reopened.Add(draft));
        Assert.Equal(1, reopened.GetPage(20, 0).Total);
    }

    [Fact]
    public void Notifications_MigrateExistingEventKeysBeforeClearingRows()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "notifications.db");
        var original = new AuditDatabase(path);
        Assert.True(original.Initialize());
        var draft = new NotificationDraft("任务", "warn", "部分失败", "失败 1", "job:existing");
        Assert.True(new NotificationStore(original).Add(draft));
        using (var connection = original.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TABLE IF EXISTS notification_seen; PRAGMA user_version = 3;";
            command.ExecuteNonQuery();
        }

        var migrated = new AuditDatabase(path);
        Assert.True(migrated.Initialize());
        var store = new NotificationStore(migrated);
        Assert.Equal(1, store.Clear());
        Assert.False(store.Add(draft));
        Assert.Empty(store.GetPage(20, 0).Items);
    }

    [Fact]
    public void Notifications_CanBrowseMoreThanOnePage()
    {
        using var workspace = new TempWorkspace();
        var database = new AuditDatabase(Path.Combine(workspace.Root, "notifications.db"));
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        for (var index = 0; index < 205; index++)
        {
            Assert.True(store.Add(new NotificationDraft("任务", "info", $"任务 {index}", "完成", null)));
        }

        var first = store.GetPage(200, 0);
        var second = store.GetPage(200, 200);
        Assert.Equal(205, first.Total);
        Assert.Equal(205, first.Unread);
        Assert.Equal(200, first.Items.Count);
        Assert.Equal(5, second.Items.Count);
        Assert.Equal("任务 0", second.Items[^1].Title);
    }

    [Fact]
    public void Notifications_UnavailableDatabaseReportsFailure()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "unavailable.db");
        Directory.CreateDirectory(path);
        var store = new NotificationStore(new AuditDatabase(path));
        Assert.Throws<InvalidOperationException>(() => store.GetPage(20, 0));
    }

    [Fact]
    public void Notifications_InitiallyUnavailableDatabaseRecoversWithoutRestart()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "notifications.db");
        var original = new AuditDatabase(path);
        Assert.True(original.Initialize());
        using (var connection = original.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA user_version = 999;";
            command.ExecuteNonQuery();
        }

        var unavailable = new AuditDatabase(path);
        Assert.False(unavailable.Initialize());
        var store = new NotificationStore(unavailable);
        var draft = new NotificationDraft("任务", "err", "执行结果未知", "请人工核对", "job:queued");
        Assert.True(store.Add(draft));

        using (var connection = original.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"PRAGMA user_version = {AuditDatabase.SchemaVersion};";
            command.ExecuteNonQuery();
        }

        var page = store.GetPage(20, 0);
        Assert.Single(page.Items);
        Assert.Equal("执行结果未知", page.Items[0].Title);
        Assert.False(File.Exists(path + ".notifications.pending.jsonl"));
        Assert.False(store.Add(draft));
    }

    [Fact]
    public void Notifications_RecoveryDoesNotQuarantineAnUnreadableDatabase()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "notifications.db");
        File.WriteAllText(path, "not a database");
        var store = new NotificationStore(new AuditDatabase(path));

        Assert.Throws<InvalidOperationException>(() => store.GetPage(20, 0));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        Assert.Equal("not a database", reader.ReadToEnd());
        Assert.Single(Directory.GetFiles(workspace.Root, "notifications.db*"));
    }

    [Fact]
    public void Notifications_QueueDatabaseFailuresAndRecoverAfterReopenWithoutDuplicates()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "notifications.db");
        var database = new AuditDatabase(path);
        Assert.True(database.Initialize());
        var store = new NotificationStore(database);
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TABLE notification; PRAGMA user_version = 3;";
            command.ExecuteNonQuery();
        }

        var draft = new NotificationDraft("任务", "err", "执行结果未知", "请人工核对", "job:queued");
        Assert.True(store.Add(draft));
        Assert.True(store.Add(draft));
        Assert.True(store.Add(new NotificationDraft("状态", "warn", "状态恶化", "请检查", null)));
        var queued = File.ReadAllText(path + ".notifications.pending.jsonl");
        var queuedAt = DateTimeOffset.UtcNow;
        System.Threading.Thread.Sleep(30);
        Assert.Throws<SqliteException>(() => store.GetPage(20, 0));

        var restored = new AuditDatabase(path);
        Assert.True(restored.Initialize());
        var reopened = new NotificationStore(restored);
        var page = reopened.GetPage(20, 0);
        Assert.Equal(2, page.Items.Count);
        Assert.Contains(page.Items, item => item.Title == "执行结果未知");
        Assert.All(page.Items, item => Assert.True(DateTimeOffset.Parse(item.At) <= queuedAt));

        File.WriteAllText(path + ".notifications.pending.jsonl", queued);
        Assert.Equal(2, reopened.GetPage(20, 0).Total);
        Assert.False(reopened.Add(draft));
        Assert.Equal(2, reopened.Clear());
        Assert.Empty(new NotificationStore(restored).GetPage(20, 0).Items);
    }
}
