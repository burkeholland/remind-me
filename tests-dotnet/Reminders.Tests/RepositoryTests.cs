using Reminders.Core;
using Reminders.Infrastructure;
using Reminders_App;

namespace Reminders.Tests;

[TestClass]
public sealed class RepositoryTests
{
    private static readonly ReminderList List = new("List/example", "Reminders", Count: 1);

    [TestMethod]
    public async Task SnapshotAndPendingUpdateRoundTrip()
    {
        await WithRepository(async repository =>
        {
            var remote = Reminder("Reminder/one", "Remote title", "tag-1");
            await repository.ReplaceSnapshotAsync(new ReminderSnapshot([List], [remote]));

            Assert.AreEqual("Remote title", (await repository.GetReminderAsync(remote.Id))?.Title);

            var local = remote.Copy();
            local.Title = "Queued title";
            local.IsPending = true;
            await repository.EnqueueAsync(new PendingMutation(
                "mutation-1",
                MutationKind.Update,
                local.Id,
                local,
                "tag-1",
                MutationState.Pending,
                null,
                DateTimeOffset.UtcNow));

            await repository.ReplaceSnapshotAsync(new ReminderSnapshot(
                [List],
                [Reminder(remote.Id, "Newer remote title", "tag-2")]));

            var cached = await repository.GetReminderAsync(remote.Id);
            Assert.AreEqual("Queued title", cached?.Title);
            Assert.IsTrue(cached?.IsPending);
            Assert.HasCount(1, await repository.GetPendingMutationsAsync());
        });
    }

    [TestMethod]
    public async Task NotificationStateIsDeduplicatedByDueTime()
    {
        await WithRepository(async repository =>
        {
            var due = DateTimeOffset.UtcNow.AddMinutes(1);
            Assert.IsFalse(await repository.WasNotifiedAsync("Reminder/one", due));
            await repository.MarkNotifiedAsync("Reminder/one", due);
            await repository.MarkNotifiedAsync("Reminder/one", due);
            Assert.IsTrue(await repository.WasNotifiedAsync("Reminder/one", due));
        });
    }

    [TestMethod]
    public async Task ConflictStateSurvivesRepositoryReload()
    {
        await WithRepository(async repository =>
        {
            var local = Reminder("Reminder/conflict", "Local", "tag-1");
            await repository.EnqueueAsync(new PendingMutation(
                "mutation-conflict",
                MutationKind.Update,
                local.Id,
                local,
                "tag-1",
                MutationState.Pending,
                null,
                DateTimeOffset.UtcNow));
            await repository.UpdateMutationStateAsync(
                "mutation-conflict", MutationState.Conflict, "Remote changed.");

            var mutations = await repository.GetPendingMutationsAsync();
            Assert.HasCount(1, mutations);
            var mutation = mutations[0];
            Assert.AreEqual(MutationState.Conflict, mutation.State);
            Assert.AreEqual("Remote changed.", mutation.Error);
            Assert.IsTrue((await repository.GetReminderAsync(local.Id))?.HasConflict);
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CustomDatePreservesTimeAndAllDay(bool allDay)
    {
        await WithRepository(async repository =>
        {
            var reminder = Reminder("Reminder/date", "Date test", "tag-1");
            reminder.AllDay = allDay;
            var original = DateTime.Today.AddHours(allDay ? 0 : 14.5);
            reminder.DueUtc = new DateTimeOffset(original, TimeZoneInfo.Local.GetUtcOffset(original));
            await repository.ReplaceSnapshotAsync(new ReminderSnapshot([List], [reminder]));
            await using var model = new MainViewModel(repository);
            var target = DateTime.Today.AddMonths(3).AddDays(4);

            await model.SetInlineDateAsync(reminder, target);

            var saved = await repository.GetReminderAsync(reminder.Id);
            Assert.IsNotNull(saved);
            Assert.AreEqual(target, saved.DueUtc?.ToLocalTime().Date);
            Assert.AreEqual(original.TimeOfDay, saved.DueUtc?.ToLocalTime().TimeOfDay);
            Assert.AreEqual(allDay, saved.AllDay);
            await model.SetInlineDateAsync(saved, "Clear");
            Assert.IsNull((await repository.GetReminderAsync(reminder.Id))?.DueUtc);
        });
    }

    [TestMethod]
    public async Task FailedDateSaveDoesNotChangeTheVisibleRow()
    {
        await WithRepository(async repository =>
        {
            var reminder = Reminder("Reminder/date-failure", "Date failure", "tag-1");
            reminder.RemoteTag = null;
            reminder.DueUtc = DateTimeOffset.Now.AddDays(-1);
            await repository.ReplaceSnapshotAsync(new ReminderSnapshot([List], [reminder]));
            await using var model = new MainViewModel(repository);
            var originalDate = reminder.DueUtc;

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => model.SetInlineDateAsync(reminder, DateTime.Today.AddDays(12)));

            Assert.AreEqual(originalDate, reminder.DueUtc);
            Assert.AreEqual(originalDate, (await repository.GetReminderAsync(reminder.Id))?.DueUtc);
            Assert.IsEmpty(await repository.GetPendingMutationsAsync());
        });
    }

    [TestMethod]
    public async Task CompletionIsDurableDuringFeedbackAndMovesOnlyAfterPause()
    {
        await WithRepository(async repository =>
        {
            var reminder = Reminder("Reminder/complete", "Completion test", "tag-1");
            await repository.ReplaceSnapshotAsync(new ReminderSnapshot([List], [reminder]));
            await using var model = new MainViewModel(repository);
            await model.SetViewFilterAsync("List");
            var row = model.ActiveReminders.Single();
            var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.Status))
                {
                    saved.TrySetResult();
                }
            };

            var completion = model.ToggleCompletedAsync(row);
            await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue((await repository.GetReminderAsync(row.Id))?.Completed);
            Assert.IsTrue(row.IsCompleting);
            Assert.IsFalse(row.CanInlineEdit);
            Assert.IsFalse(completion.IsCompleted);
            await model.ToggleCompletedAsync(row);
            Assert.HasCount(1, await repository.GetPendingMutationsAsync());

            await model.SetViewFilterAsync("List");
            Assert.AreSame(row, model.ActiveReminders.Single());
            Assert.IsEmpty(model.CompletedReminders);
            await completion;
            Assert.IsEmpty(model.ActiveReminders);
            Assert.AreEqual(row.Id, model.CompletedReminders.Single().Id);
            Assert.IsFalse(row.IsCompleting);

            await model.ToggleCompletedAsync(model.CompletedReminders.Single());
            Assert.AreEqual(row.Id, model.ActiveReminders.Single().Id);
            Assert.IsEmpty(model.CompletedReminders);
        });
    }

    [TestMethod]
    public async Task FailedCompletionRestoresInteractiveRow()
    {
        await WithRepository(async repository =>
        {
            var reminder = Reminder("Reminder/failure", "Failure test", "tag-1");
            reminder.RemoteTag = null;
            await repository.ReplaceSnapshotAsync(new ReminderSnapshot([List], [reminder]));
            await using var model = new MainViewModel(repository);
            await model.SetViewFilterAsync("List");
            var row = model.ActiveReminders.Single();

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => model.ToggleCompletedAsync(row));

            Assert.IsFalse(row.IsCompleting);
            Assert.IsFalse(model.ActiveReminders.Single().Completed);
            Assert.IsEmpty(await repository.GetPendingMutationsAsync());
        });
    }

    private static async Task WithRepository(Func<IReminderRepository, Task> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"irw-{Guid.NewGuid():N}.db");
        try
        {
            var repository = new SqliteReminderRepository(path);
            await repository.InitializeAsync();
            await action(repository);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    private static ReminderItem Reminder(string id, string title, string tag) => new()
    {
        Id = id,
        ListId = List.Id,
        Title = title,
        RemoteTag = tag
    };
}
