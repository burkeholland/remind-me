using Reminders.Core;
using Reminders.Infrastructure;

namespace Reminders.Tests;

[TestClass]
public sealed class SyncServiceTests
{
    [TestMethod]
    public async Task CreateIsReconciledWithoutKeepingTheLocalId()
    {
        var worker = new FakeWorker();
        await using var context = await TestRepository.CreateAsync();
        var local = new ReminderItem
        {
            Id = "local/test",
            ListId = "List/example",
            Title = "New",
            IsPending = true
        };
        await context.Repository.EnqueueAsync(new PendingMutation(
            "mutation-create",
            MutationKind.Create,
            local.Id,
            local,
            null,
            MutationState.Pending,
            null,
            DateTimeOffset.UtcNow));
        var sync = new SyncService(context.Repository, worker);

        var result = await sync.SyncAsync();

        Assert.AreEqual(1, result.Sent);
        Assert.AreEqual(1, worker.CreateCalls);
        Assert.IsNull(await context.Repository.GetReminderAsync("local/test"));
        Assert.IsNotNull(await context.Repository.GetReminderAsync("Reminder/created"));
        Assert.HasCount(0, await context.Repository.GetPendingMutationsAsync());
    }

    [TestMethod]
    public async Task StaleUpdateIsSurfacedAsConflictAndNotSent()
    {
        var worker = new FakeWorker();
        worker.Delta = new ReminderSync(
            true,
            "cursor-2",
            [new ReminderList("List/example", "Reminders")],
            [new ReminderItem
            {
                Id = "Reminder/existing",
                ListId = "List/example",
                Title = "Remote",
                RemoteTag = "tag-2"
            }],
            []);
        await using var context = await TestRepository.CreateAsync();
        var local = new ReminderItem
        {
            Id = "Reminder/existing",
            ListId = "List/example",
            Title = "Local",
            RemoteTag = "tag-1",
            IsPending = true
        };
        await context.Repository.EnqueueAsync(new PendingMutation(
            "mutation-stale",
            MutationKind.Update,
            local.Id,
            local,
            "tag-1",
            MutationState.Pending,
            null,
            DateTimeOffset.UtcNow));
        var sync = new SyncService(context.Repository, worker);

        var result = await sync.SyncAsync();

        Assert.AreEqual(1, result.Conflicts);
        Assert.AreEqual(0, worker.UpdateCalls);
        Assert.AreEqual(
            MutationState.Conflict,
            (await context.Repository.GetPendingMutationsAsync()).Single().State);
    }

    [TestMethod]
    public async Task BatchedFirstSyncShowsEachBatchAndKeepsEverything()
    {
        static ReminderItem Item(string id) =>
            new() { Id = id, ListId = "List/example", Title = id };
        var worker = new FakeWorker();
        worker.Deltas.Enqueue(new ReminderSync(
            true, "backfill-1", [new ReminderList("List/example", "Reminders")],
            [Item("Reminder/new")], [], More: true));
        worker.Deltas.Enqueue(new ReminderSync(
            false, "backfill-2", [], [Item("Reminder/old")], [], More: true));
        worker.Deltas.Enqueue(new ReminderSync(
            false, "now", [], [Item("Reminder/oldest")], ["Reminder/new"]));
        await using var context = await TestRepository.CreateAsync();
        var sync = new SyncService(context.Repository, worker);
        var batches = new List<int>();

        var result = await sync.SyncAsync(cached =>
        {
            batches.Add(cached);
            return Task.CompletedTask;
        });

        CollectionAssert.AreEqual(new[] { 1, 2 }, batches);
        CollectionAssert.AreEqual(
            new[] { null, "backfill-1", "backfill-2" }, worker.Cursors);
        Assert.AreEqual(2, result.Downloaded);
        Assert.AreEqual("now", await context.Repository.GetStateAsync("reminder_cursor"));
        Assert.IsNull(await context.Repository.GetReminderAsync("Reminder/new"));
        Assert.IsNotNull(await context.Repository.GetReminderAsync("Reminder/oldest"));
    }

    [TestMethod]
    public void ReminderItemExposesInlineAndCompletedPresentationState()
    {
        var item = new ReminderItem
        {
            Id = "Reminder/1",
            ListId = "List/1",
            Title = "Pay electric bill",
            Notes = "Account #88412",
            DueUtc = DateTimeOffset.Now.AddDays(-1).ToUniversalTime(),
            AllDay = true,
            Flagged = true
        };

        Assert.IsTrue(item.IsCollapsedRow);
        Assert.IsFalse(item.IsSelected);
        Assert.IsTrue(item.IsOverdue);
        Assert.IsTrue(item.HasNotesPreview);
        Assert.AreEqual("⚑ Flagged", item.FlagPillLabel);
        Assert.AreEqual("Yesterday", item.RowDueText);

        var changedProperties = new List<string>();
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                changedProperties.Add(e.PropertyName);
        };

        item.IsSelected = true;
        Assert.IsTrue(item.IsSelected);
        Assert.IsFalse(item.IsCollapsedRow);
        CollectionAssert.Contains(changedProperties, nameof(ReminderItem.IsSelected));
        CollectionAssert.Contains(changedProperties, nameof(ReminderItem.IsCollapsedRow));

        item.Completed = true;
        item.ModifiedUtc = DateTimeOffset.UtcNow;
        Assert.IsFalse(item.IsOverdue);
        StringAssert.Contains(item.CompletedStatusText, "Completed");
    }

    private sealed class FakeWorker : ICloudWorker
    {
        public ReminderSync Delta { get; set; } = new(true, "cursor-1", [], [], []);
        public Queue<ReminderSync> Deltas { get; } = new();
        public List<string?> Cursors { get; } = [];
        public int CreateCalls { get; private set; }
        public int UpdateCalls { get; private set; }

        public Task<ConnectionResult> ConnectAsync(
            string username, string? password, bool useStoredPassword,
            bool rememberPassword, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConnectionResult(true, false, useStoredPassword));

        public Task<ConnectionResult> VerifyTwoFactorAsync(
            string code, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConnectionResult(true, false, false));

        public Task<ReminderSync> SyncAsync(
            string? cursor, CancellationToken cancellationToken = default)
        {
            Cursors.Add(cursor);
            return Task.FromResult(Deltas.Count > 0 ? Deltas.Dequeue() : Delta);
        }

        public Task<ReminderItem> CreateAsync(
            ReminderItem reminder, string clientMutationId,
            CancellationToken cancellationToken = default)
        {
            CreateCalls++;
            var created = new ReminderItem
            {
                Id = "Reminder/created",
                ListId = reminder.ListId,
                Title = reminder.Title,
                Notes = reminder.Notes,
                Completed = reminder.Completed,
                DueUtc = reminder.DueUtc,
                AllDay = reminder.AllDay,
                TimeZone = reminder.TimeZone,
                Priority = reminder.Priority,
                Flagged = reminder.Flagged,
                RemoteTag = "tag-created"
            };
            return Task.FromResult(created);
        }

        public Task<ReminderItem> UpdateAsync(
            ReminderItem reminder, string expectedRemoteTag,
            CancellationToken cancellationToken = default)
        {
            UpdateCalls++;
            return Task.FromResult(reminder);
        }

        public Task DeleteAsync(
            ReminderItem reminder, string expectedRemoteTag,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ForgetAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestRepository : IAsyncDisposable
    {
        public required SqliteReminderRepository Repository { get; init; }
        public required string Path { get; init; }

        public static async Task<TestRepository> CreateAsync()
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), $"irw-sync-{Guid.NewGuid():N}.db");
            var repository = new SqliteReminderRepository(path);
            await repository.InitializeAsync();
            return new TestRepository { Repository = repository, Path = path };
        }

        public ValueTask DisposeAsync()
        {
            File.Delete(Path);
            File.Delete(Path + "-wal");
            File.Delete(Path + "-shm");
            return ValueTask.CompletedTask;
        }
    }
}
