using Microsoft.UI.Xaml;

namespace Reminders_App;

public partial class App : Application
{
    private const string ActivateEventName = "Local\\iCloudRemindersWindows_Activate";
    private static readonly Mutex SingleInstance = new(
        initiallyOwned: false,
        name: "Local\\iCloudRemindersWindows");
    private static readonly bool OwnsSingleInstance = AcquireSingleInstance();
    private EventWaitHandle? _activateEvent;
    private MainWindow? _window;

    private static bool AcquireSingleInstance()
    {
        try
        {
            return SingleInstance.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!OwnsSingleInstance)
        {
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
                existingEvent.Set();
            }
            catch
            {
            }
            Exit();
            return;
        }
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _window = new MainWindow();
        _window.BringToFront();

        _ = Task.Run(() =>
        {
            while (_activateEvent.WaitOne())
            {
                _window.DispatcherQueue.TryEnqueue(() => _window.BringToFront());
            }
        });
    }
}
