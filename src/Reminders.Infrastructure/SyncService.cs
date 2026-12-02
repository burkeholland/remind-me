using Reminders.Core;

namespace Reminders.Infrastructure;

public sealed class SyncService(
    IReminderRepository repository,
    ICloudWorker worker) : ISyncService
{
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private int _consecutiveFailures;
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;

    public bool IsRunning => _syncGate.CurrentCount == 0;

    public Task<SyncResult> SyncAsync(CancellationToken cancellationToken = default) =>
        SyncAsync(null, cancellationToken);

    public async Task<SyncResult> SyncAsync(
        Func<int, Task>? batchLoaded, CancellationToken cancellationToken = default)
    {
        if (DateTimeOffset.UtcNow < _notBefore)
        {
            throw new InvalidOperationException(
                $"Sync is backing off until {_notBefore.ToLocalTime():t}.");
        }
        if (!await _syncGate.WaitAsync(0, cancellationToken))
        {
            return new SyncResult(0, 0, 0, DateTimeOffset.UtcNow);
        }

        try
        {
            var cursor = await repository.GetStateAsync("reminder_cursor", cancellationToken);
            var downloaded = 0;
            var replaced = false;
            ReminderSync delta;
            IReadOnlyList<ReminderItem> snapshot;
            do
            {
                delta = await worker.SyncAsync(cursor, cancellationToken);
                snapshot = await ApplyAsync(delta, cancellationToken);
                await repository.SetStateAsync("reminder_cursor", delta.Cursor, cancellationToken);
                replaced |= delta.Full;
                downloaded = replaced ? snapshot.Count : downloaded + delta.Reminders.Count;
                if (delta.More && string.Equals(cursor, delta.Cursor, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("iCloud repeated a sync position.");
                }
                cursor = delta.Cursor;
                if (delta.More && batchLoaded is not null)
                {
                    await batchLoaded(snapshot.Count);
                }
            }
            while (delta.More);

            var pending = await repository.GetPendingMutationsAsync(cancellationToken);
            var remote = snapshot.ToDictionary(item => item.Id, StringComparer.Ordinal);
            var sent = 0;
            var conflicts = 0;

            foreach (var mutation in pending.Where(item => item.State != MutationState.Conflict))
            {
                try
                {
                    await repository.UpdateMutationStateAsync(
                        mutation.Id, MutationState.Sending, cancellationToken: cancellationToken);
                    if (mutation.Kind == MutationKind.Create)
                    {
                        var created = await worker.CreateAsync(
                            mutation.Payload, mutation.Id, cancellationToken);
                        await repository.ReplaceReminderAsync(created, cancellationToken);
                        await repository.RemoveReminderAsync(mutation.ReminderId, cancellationToken);
                    }
                    else
                    {
                        if (mutation.ExpectedRemoteTag is null ||
                            !remote.TryGetValue(mutation.ReminderId, out var baseRemote) ||
                            !string.Equals(
                                baseRemote.RemoteTag,
                                mutation.ExpectedRemoteTag,
                                StringComparison.Ordinal))
                        {
                            throw new ConflictException(
                                "The remote reminder changed after the local edit.");
                        }

                        if (mutation.Kind == MutationKind.Update)
                        {
                            var updated = await worker.UpdateAsync(
                                mutation.Payload,
                                mutation.ExpectedRemoteTag,
                                cancellationToken);
                            await repository.ReplaceReminderAsync(updated, cancellationToken);
                        }
                        else
                        {
                            await worker.DeleteAsync(
                                mutation.Payload,
                                mutation.ExpectedRemoteTag,
                                cancellationToken);
                            await repository.RemoveReminderAsync(mutation.ReminderId, cancellationToken);
                        }
                    }

                    await repository.RemoveMutationAsync(mutation.Id, cancellationToken);
                    sent++;
                }
                catch (ConflictException error)
                {
                    await repository.UpdateMutationStateAsync(
                        mutation.Id, MutationState.Conflict, error.Message, cancellationToken);
                    conflicts++;
                }
                catch (Exception error)
                {
                    // A create response can be lost after Apple accepted it. It is
                    // deliberately not retried until the user resolves the outcome.
                    var state = mutation.Kind == MutationKind.Create
                        ? MutationState.Conflict
                        : MutationState.Failed;
                    await repository.UpdateMutationStateAsync(
                        mutation.Id, state, error.Message, cancellationToken);
                    if (state == MutationState.Conflict)
                    {
                        conflicts++;
                    }
                    throw;
                }
            }

            await repository.SetStateAsync(
                "last_successful_sync",
                DateTimeOffset.UtcNow.ToString("O"),
                cancellationToken);
            _consecutiveFailures = 0;
            _notBefore = DateTimeOffset.MinValue;
            return new SyncResult(
                downloaded,
                sent,
                conflicts,
                DateTimeOffset.UtcNow);
        }
        catch
        {
            _consecutiveFailures++;
            var seconds = Math.Min(300, 10 * Math.Pow(2, _consecutiveFailures - 1));
            _notBefore = DateTimeOffset.UtcNow.AddSeconds(seconds);
            throw;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<IReadOnlyList<ReminderItem>> ApplyAsync(
        ReminderSync delta, CancellationToken cancellationToken)
    {
        IReadOnlyList<ReminderList> lists;
        IReadOnlyList<ReminderItem> reminders;
        if (delta.Full)
        {
            lists = delta.Lists;
            reminders = delta.Reminders;
        }
        else
        {
            lists = await repository.GetListsAsync(cancellationToken);
            var merged = (await repository.GetRemindersAsync(cancellationToken: cancellationToken))
                .ToDictionary(item => item.Id, StringComparer.Ordinal);
            foreach (var removed in delta.DeletedIds)
            {
                merged.Remove(removed);
            }
            foreach (var item in delta.Reminders)
            {
                if (item.Deleted)
                {
                    merged.Remove(item.Id);
                }
                else
                {
                    merged[item.Id] = item;
                }
            }
            reminders = merged.Values.ToList();
        }
        await repository.ReplaceSnapshotAsync(
            new ReminderSnapshot(lists, reminders), cancellationToken);
        return reminders;
    }
}
