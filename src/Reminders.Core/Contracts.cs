namespace Reminders.Core;

public interface IReminderRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ReminderList>> GetListsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ReminderItem>> GetRemindersAsync(
        string? listId = null,
        CancellationToken cancellationToken = default);
    Task<ReminderItem?> GetReminderAsync(
        string reminderId,
        CancellationToken cancellationToken = default);
    Task ReplaceSnapshotAsync(
        ReminderSnapshot snapshot,
        CancellationToken cancellationToken = default);
    Task ReplaceReminderAsync(
        ReminderItem reminder,
        CancellationToken cancellationToken = default);
    Task RemoveReminderAsync(
        string reminderId,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingMutation>> GetPendingMutationsAsync(
        CancellationToken cancellationToken = default);
    Task EnqueueAsync(
        PendingMutation mutation,
        CancellationToken cancellationToken = default);
    Task RemoveMutationAsync(
        string mutationId,
        CancellationToken cancellationToken = default);
    Task UpdateMutationStateAsync(
        string mutationId,
        MutationState state,
        string? error = null,
        CancellationToken cancellationToken = default);
    Task<bool> WasNotifiedAsync(
        string reminderId,
        DateTimeOffset dueUtc,
        CancellationToken cancellationToken = default);
    Task MarkNotifiedAsync(
        string reminderId,
        DateTimeOffset dueUtc,
        CancellationToken cancellationToken = default);
    Task<string?> GetStateAsync(
        string key,
        CancellationToken cancellationToken = default);
    Task SetStateAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default);
}

public interface ICloudWorker : IAsyncDisposable
{
    Task<ConnectionResult> ConnectAsync(
        string username,
        string? password,
        bool useStoredPassword,
        bool rememberPassword,
        CancellationToken cancellationToken = default);
    Task<ConnectionResult> VerifyTwoFactorAsync(
        string code,
        CancellationToken cancellationToken = default);
    Task ForgetAsync(CancellationToken cancellationToken = default);
    Task<ReminderSync> SyncAsync(
        string? cursor,
        CancellationToken cancellationToken = default);
    Task<ReminderItem> CreateAsync(
        ReminderItem reminder,
        string clientMutationId,
        CancellationToken cancellationToken = default);
    Task<ReminderItem> UpdateAsync(
        ReminderItem reminder,
        string expectedRemoteTag,
        CancellationToken cancellationToken = default);
    Task DeleteAsync(
        ReminderItem reminder,
        string expectedRemoteTag,
        CancellationToken cancellationToken = default);
}

public sealed class ConflictException(string message) : InvalidOperationException(message);

public sealed class ReauthenticationRequiredException(string message) : InvalidOperationException(message);

public interface ISyncService
{
    bool IsRunning { get; }
    Task<SyncResult> SyncAsync(CancellationToken cancellationToken = default) =>
        SyncAsync(null, cancellationToken);

    /// <summary>
    /// Syncs with iCloud. A first sync arrives in batches; <paramref name="batchLoaded"/>
    /// runs after each saved batch with the number of reminders cached so far.
    /// </summary>
    Task<SyncResult> SyncAsync(
        Func<int, Task>? batchLoaded, CancellationToken cancellationToken = default);
}
