using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Reminders.Core;

namespace Reminders_App;

public sealed class NotificationService : IDisposable
{
    private bool _initialized;

    public event Action<string>? ReminderActivated;

    public void Initialize()
    {
        if (_initialized)
        {
            return;
        }
        AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
        AppNotificationManager.Default.Register();
        _initialized = true;
    }

    public Task NotifyAsync(ReminderItem reminder)
    {
        var notification = new AppNotificationBuilder()
            .AddArgument("reminderId", reminder.Id)
            .AddText("Reminder due")
            .AddText(reminder.Title)
            .BuildNotification();
        AppNotificationManager.Default.Show(notification);
        return Task.CompletedTask;
    }

    private void OnNotificationInvoked(
        AppNotificationManager sender,
        AppNotificationActivatedEventArgs args)
    {
        if (args.Arguments.TryGetValue("reminderId", out var reminderId))
        {
            ReminderActivated?.Invoke(reminderId);
        }
    }

    public void Dispose()
    {
        if (_initialized)
        {
            AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
            AppNotificationManager.Default.Unregister();
        }
    }
}
