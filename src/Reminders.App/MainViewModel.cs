using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Reminders.Core;
using Reminders.Infrastructure;

namespace Reminders_App;

public sealed record WeekDayItem(
    DateTime Date,
    string DayLabel,
    string DayNumber,
    bool IsSelected);

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private readonly Dictionary<string, ReminderItem> _completingReminders = [];
    private ICloudWorker? _worker;
    private IReminderRepository? _repository;
    private ISyncService? _sync;
    private AppSettings _settings = new();
    private ReminderList? _selectedList;
    private ReminderItem? _selectedReminder;
    private string _status = "Ready";
    private string _searchText = "";
    private string _quickAddTitle = "";
    private string _viewFilter = "Today";
    private DateTime? _selectedWeekDate;
    private string? _viewFilterBeforeCompactMode;
    private ReminderList? _selectedListBeforeCompactMode;
    private DateTime? _selectedWeekDateBeforeCompactMode;
    private bool _isSidebarCollapsed;
    private bool _isBusy;
    private bool _hasSyncError;
    private bool _isAuthenticated;
    private bool _requiresTwoFactor;
    private bool _needsSignIn;
    private bool _isSigningIn;
    private bool _isLoadingFirstSync;
    private string _signInProgressText = "";
    private string _signInError = "";
    private bool _showCompleted;
    private string _account = "";
    private bool _rememberPassword;
    private string _editorTitle = "";
    private string _editorNotes = "";
    private int _editorPriority;
    private bool _editorFlagged;
    private bool _editorAllDay;
    private DateTimeOffset? _editorDate;
    private TimeSpan? _editorTime;
    private bool _editorCompleted;
    private string? _activeAccount;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel() { }

    internal MainViewModel(IReminderRepository repository)
    {
        _repository = repository;
    }

    public ObservableCollection<ReminderList> Lists { get; } = [];
    public ObservableCollection<ReminderItem> Reminders { get; } = [];
    public ObservableCollection<ReminderItem> ActiveReminders { get; } = [];
    public ObservableCollection<ReminderItem> CompletedReminders { get; } = [];
    public ObservableCollection<ReminderItem> UpNextReminders { get; } = [];
    public ObservableCollection<ReminderItem> LaterReminders { get; } = [];
    public ObservableCollection<WeekDayItem> WeekDays { get; } = [];

    public DateTime ActiveHeaderDate => _selectedWeekDate ?? DateTimeOffset.Now.Date;
    public string DayAbbreviation => ActiveHeaderDate.ToString("ddd").ToUpperInvariant();
    public string DayNumber => ActiveHeaderDate.Day.ToString();
    public string LongDate => ActiveHeaderDate.ToString("dddd, MMMM d");
    public string ShortHeaderDate => ActiveHeaderDate.ToString("dddd, MMM d");

    public int TodayCount { get; private set; }
    public string TodayCountText => TodayCount == 1 ? "1 left" : $"{TodayCount} left";
    public int ScheduledCount { get; private set; }
    public int FlaggedCount { get; private set; }
    public int CompletedCount { get; private set; }
    public int TotalTodayGoal { get; private set; } = 6;
    public int TomorrowCount { get; private set; } = 4;

    public int CompletionPercent =>
        TotalTodayGoal == 0 ? 0 : Math.Clamp((CompletedCount * 100) / TotalTodayGoal, 0, 100);
    public string ProgressRatioText => $"{CompletedCount} of {TotalTodayGoal}";
    public string ProgressText => $"{CompletedCount} of {TotalTodayGoal} completed";
    public string UpNextCountText =>
        UpNextReminders.Count == 1 ? "1 item" : $"{UpNextReminders.Count} items";
    public string LaterSectionTitle => _viewFilter switch
    {
        "Today" => "Later today",
        "Scheduled" => "Upcoming schedule",
        "Flagged" => "More flagged",
        _ => "All reminders"
    };
    public string LaterCountText =>
        LaterReminders.Count == 1 ? "1 item" : $"{LaterReminders.Count} items";
    public string WeekSummaryText =>
        $"{TodayCount} reminders · 2 focus blocks";
    public string NextOpenBlockText => "11:30–1:00";
    public string TomorrowSummaryText =>
        TomorrowCount == 1 ? "1 reminder" : $"{TomorrowCount} reminders";
    public string FocusHeadlineText =>
        UpNextReminders.Count > 0 ? "Next up in 45 minutes" : "Schedule is clear";
    public string FocusSublineText =>
        "You have a 30-minute focus window.";

    public bool IsTodayView => string.Equals(_viewFilter, "Today", StringComparison.Ordinal);
    public bool IsScheduledView => string.Equals(_viewFilter, "Scheduled", StringComparison.Ordinal);
    public bool IsFlaggedView => string.Equals(_viewFilter, "Flagged", StringComparison.Ordinal);
    public bool IsCompletedView => string.Equals(_viewFilter, "Completed", StringComparison.Ordinal);
    public bool IsAllListView => string.Equals(_viewFilter, "List", StringComparison.Ordinal);

    public bool IsActiveListVisible => !IsCompletedView;
    public bool IsCompletedSectionVisible => ShowCompleted || IsCompletedView;
    public bool ShowCompletedHeaderToggle => !IsCompletedView;
    public string ShowCompletedButtonText => ShowCompleted
        ? "Hide Completed"
        : $"Show Completed ({CompletedReminders.Count})";
    public string CompletedSectionTitle => IsCompletedView
        ? $"▾   RECENTLY COMPLETED ({CompletedReminders.Count})"
        : IsTodayView
            ? $"▾   COMPLETED TODAY ({CompletedReminders.Count})"
            : $"▾   COMPLETED ({CompletedReminders.Count})";
    public bool HasCompletedReminders => CompletedReminders.Count > 0;
    public bool HasNoCompletedReminders => CompletedReminders.Count == 0;
    public bool HasNoActiveReminders => ActiveReminders.Count == 0 && !IsCompletedView;

    public string HeaderSubtitle => _viewFilter switch
    {
        "Today" => ShortHeaderDate,
        "Scheduled" => $"{ScheduledCount} upcoming",
        "Flagged" => $"{FlaggedCount} flagged",
        "Completed" => $"{CompletedReminders.Count} recently completed",
        "List" => $"{ActiveReminders.Count} active · {SelectedList?.FormattedCount ?? "0"} total",
        _ => ShortHeaderDate
    };

    public string QuickAddPlaceholder => _viewFilter switch
    {
        "Today" => "Add a reminder for today...",
        "Scheduled" => "Add a scheduled reminder...",
        "Flagged" => "Add a flagged reminder...",
        _ => "Add a reminder..."
    };

    public bool IsSidebarCollapsed
    {
        get => _isSidebarCollapsed;
        set
        {
            if (Set(ref _isSidebarCollapsed, value))
            {
                OnPropertyChanged(nameof(SidebarWidth));
            }
        }
    }

    public double SidebarWidth => _isSidebarCollapsed ? 76 : 270;

    public string ViewTitle => _viewFilter switch
    {
        "List" => SelectedList?.Title ?? "Reminders",
        _ => _viewFilter
    };

    public string ViewSubtitle => _viewFilter switch
    {
        "Today" => $"A calm plan for {LongDate}",
        "Scheduled" => "Everything scheduled on your calendar",
        "Flagged" => "The reminders you marked for priority focus",
        "List" => $"{SelectedList?.FormattedCount ?? "0"} total in {SelectedList?.Title ?? "Reminders"}",
        _ => $"A calm plan for {LongDate}"
    };

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (Set(ref _searchText, value))
            {
                _ = RefreshFilteredAsync();
            }
        }
    }

    public string QuickAddTitle
    {
        get => _quickAddTitle;
        set => Set(ref _quickAddTitle, value);
    }

    public string Account
    {
        get => _account;
        set
        {
            if (Set(ref _account, value))
            {
                OnPropertyChanged(nameof(HasSavedPassword));
            }
        }
    }

    public bool HasSavedPassword =>
        _settings.PasswordSaved == true &&
        !string.IsNullOrWhiteSpace(_settings.Username) &&
        string.Equals(_settings.Username.Trim(), Account.Trim(), StringComparison.OrdinalIgnoreCase);

    public bool IsSigningIn
    {
        get => _isSigningIn;
        private set
        {
            if (Set(ref _isSigningIn, value))
            {
                OnPropertyChanged(nameof(CanEditSignIn));
            }
        }
    }

    public bool CanEditSignIn => !_isSigningIn;

    public string SignInProgressText
    {
        get => _signInProgressText;
        private set => Set(ref _signInProgressText, value);
    }

    public string SignInError
    {
        get => _signInError;
        private set
        {
            if (Set(ref _signInError, value))
            {
                OnPropertyChanged(nameof(HasSignInError));
            }
        }
    }

    public bool HasSignInError => _signInError.Length > 0;

    public string SignInHeading => RequiresTwoFactor
        ? "Check your Apple device"
        : "Sign in to iCloud";

    public string SignInSubheading => RequiresTwoFactor
        ? "Apple sent a sign-in request to your iPhone, iPad, or Mac. Tap Allow, then type the 6-digit code it shows."
        : "Use your Apple account to bring your reminders to this PC. Apple may ask you to confirm on your iPhone.";

    private bool NeedsSignIn
    {
        get => _needsSignIn;
        set
        {
            if (Set(ref _needsSignIn, value))
            {
                NotifyAppVisibilityChanged();
            }
        }
    }

    public bool RememberPassword
    {
        get => _rememberPassword;
        set => Set(ref _rememberPassword, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                NotifySyncStateChanged();
            }
        }
    }

    public bool HasSyncError
    {
        get => _hasSyncError;
        private set
        {
            if (Set(ref _hasSyncError, value))
            {
                NotifySyncStateChanged();
            }
        }
    }

    public bool IsSyncHealthy => IsAuthenticated && !HasSyncError && !IsBusy;
    public string SyncStatusText => IsBusy
        ? "Syncing... · Settings"
        : HasSyncError
            ? "Sync paused · Settings"
            : IsAuthenticated
                ? "iCloud synced · Settings"
                : "Offline · Settings";

    private void NotifySyncStateChanged()
    {
        OnPropertyChanged(nameof(IsSyncHealthy));
        OnPropertyChanged(nameof(SyncStatusText));
    }

    public bool IsAuthenticated
    {
        get => _isAuthenticated;
        private set
        {
            if (Set(ref _isAuthenticated, value))
            {
                NotifyAppVisibilityChanged();
                NotifySyncStateChanged();
            }
        }
    }

    public bool RequiresTwoFactor
    {
        get => _requiresTwoFactor;
        private set
        {
            if (Set(ref _requiresTwoFactor, value))
            {
                OnPropertyChanged(nameof(SignInHeading));
                OnPropertyChanged(nameof(SignInSubheading));
                NotifyAppVisibilityChanged();
            }
        }
    }

    public bool CanUseApp =>
        (IsAuthenticated && !_isLoadingFirstSync && !NeedsSignIn) ||
        (Lists.Count > 0 && !NeedsSignIn);
    public bool IsCompactMode => AlwaysOnTop && CanUseApp;

    private void NotifyAppVisibilityChanged()
    {
        OnPropertyChanged(nameof(CanUseApp));
        OnPropertyChanged(nameof(IsCompactMode));
    }

    public bool ShowCompleted
    {
        get => _showCompleted;
        set
        {
            if (Set(ref _showCompleted, value))
            {
                _settings.ShowCompleted = value;
                _ = _settings.SaveAsync();
                OnPropertyChanged(nameof(IsCompletedSectionVisible));
                OnPropertyChanged(nameof(ShowCompletedButtonText));
                _ = RefreshFilteredAsync();
            }
        }
    }

    public void ToggleShowCompleted() => ShowCompleted = !ShowCompleted;

    public bool AlwaysOnTop => _settings.AlwaysOnTop;

    public async Task SetAlwaysOnTopAsync(bool enabled)
    {
        var previous = _settings.AlwaysOnTop;
        _settings.AlwaysOnTop = enabled;
        try
        {
            await _settings.SaveAsync();
        }
        catch
        {
            _settings.AlwaysOnTop = previous;
            OnPropertyChanged(nameof(AlwaysOnTop));
            OnPropertyChanged(nameof(IsCompactMode));
            throw;
        }
        await SetCompactViewAsync(enabled);
        OnPropertyChanged(nameof(AlwaysOnTop));
        OnPropertyChanged(nameof(IsCompactMode));
    }

    private async Task SetCompactViewAsync(bool enabled)
    {
        if (enabled)
        {
            if (_viewFilterBeforeCompactMode is not null)
            {
                return;
            }
            _viewFilterBeforeCompactMode = _viewFilter;
            _selectedListBeforeCompactMode = _selectedList;
            _selectedWeekDateBeforeCompactMode = _selectedWeekDate;
            _selectedList = null;
            _selectedWeekDate = null;
            _viewFilter = "Today";
            SelectReminder(null);
            OnPropertyChanged(nameof(SelectedList));
        }
        else if (_viewFilterBeforeCompactMode is not null)
        {
            _viewFilter = _viewFilterBeforeCompactMode;
            _selectedList = _selectedListBeforeCompactMode;
            _selectedWeekDate = _selectedWeekDateBeforeCompactMode;
            _viewFilterBeforeCompactMode = null;
            _selectedListBeforeCompactMode = null;
            _selectedWeekDateBeforeCompactMode = null;
            SelectReminder(null);
            OnPropertyChanged(nameof(SelectedList));
        }
        else
        {
            return;
        }

        NotifyFilterStateChanged();
        await RefreshFilteredAsync();
    }

    public ReminderList? SelectedList
    {
        get => _selectedList;
        set
        {
            if (Set(ref _selectedList, value))
            {
                SelectReminder(null);
                _ = RefreshFilteredAsync();
            }
        }
    }

    public ReminderItem? SelectedReminder => _selectedReminder;
    public bool CanEditSelected =>
        _selectedReminder is not null &&
        ReminderRules.SupportsEditing(_selectedReminder);
    public bool HasSelected => _selectedReminder is not null;
    public bool HasSelectedConflict => _selectedReminder?.HasConflict == true;
    public bool IsSelectedReadOnly => _selectedReminder?.Unsupported == true;

    public string EditorTitle
    {
        get => _editorTitle;
        set => Set(ref _editorTitle, value);
    }

    public string EditorNotes
    {
        get => _editorNotes;
        set => Set(ref _editorNotes, value);
    }

    public int EditorPriority
    {
        get => _editorPriority;
        set => Set(ref _editorPriority, value);
    }

    public bool EditorFlagged
    {
        get => _editorFlagged;
        set => Set(ref _editorFlagged, value);
    }

    public bool EditorAllDay
    {
        get => _editorAllDay;
        set => Set(ref _editorAllDay, value);
    }

    public DateTimeOffset? EditorDate
    {
        get => _editorDate;
        set => Set(ref _editorDate, value);
    }

    public TimeSpan? EditorTime
    {
        get => _editorTime;
        set => Set(ref _editorTime, value);
    }

    public bool EditorCompleted
    {
        get => _editorCompleted;
        set => Set(ref _editorCompleted, value);
    }

    public async Task InitializeAsync()
    {
        _settings = await AppSettings.LoadAsync();
        OnPropertyChanged(nameof(AlwaysOnTop));
        OnPropertyChanged(nameof(IsCompactMode));
        Account = _settings.Username ?? "";
        RememberPassword = _settings.RememberPassword;
        _showCompleted = _settings.ShowCompleted;
        OnPropertyChanged(nameof(ShowCompleted));
        OnPropertyChanged(nameof(IsCompletedSectionVisible));
        OnPropertyChanged(nameof(ShowCompletedButtonText));
        if (string.IsNullOrWhiteSpace(Account))
        {
            Status = "Sign in to connect iCloud Reminders.";
            return;
        }

        await InitializeAccountStorageAsync(Account);
        await RefreshCachedAsync();
        _ = ConnectInBackgroundAsync();
    }

    private Task ConnectInBackgroundAsync() =>
        ConnectAsync(null, useStored: true, interactive: false);

    public async Task SignInAsync(string password)
    {
        if (IsSigningIn)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(Account) || string.IsNullOrWhiteSpace(password))
        {
            SignInError = "Enter your Apple account email and password.";
            return;
        }
        await PrepareAccountAsync();
        await ConnectAsync(password, useStored: false, interactive: true);
    }

    public async Task UseStoredPasswordAsync()
    {
        if (IsSigningIn)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(Account))
        {
            SignInError = "Enter your Apple account email.";
            return;
        }
        await PrepareAccountAsync();
        await ConnectAsync(null, useStored: true, interactive: true);
    }

    private async Task PrepareAccountAsync()
    {
        SignInError = "";
        _settings.Username = Account.Trim();
        _settings.RememberPassword = RememberPassword;
        await _settings.SaveAsync();
        await InitializeAccountStorageAsync(Account);
    }

    public async Task VerifyTwoFactorAsync(string code)
    {
        if (IsSigningIn || !RequiresTwoFactor)
        {
            return;
        }
        code = code.Trim();
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
        {
            SignInError = "Enter the 6-digit code from your Apple device.";
            return;
        }
        if (_worker is null)
        {
            await CancelTwoFactorAsync();
            SignInError = "Your sign-in expired. Sign in again to get a new code.";
            return;
        }
        SignInError = "";
        IsSigningIn = true;
        IsBusy = true;
        SignInProgressText = "Checking the code...";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            ConnectionResult result;
            try
            {
                result = await _worker.VerifyTwoFactorAsync(code, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                await RestartWorkerAsync();
                IsAuthenticated = false;
                NeedsSignIn = true;
                SignInError = "Apple didn't respond in time. Sign in again to get a new code.";
                return;
            }
            catch (ReauthenticationRequiredException)
            {
                SignInError = "Apple didn't accept that code. Check it and try again, or start over to get a new one.";
                return;
            }
            catch (Exception error)
            {
                SignInError = error.Message;
                return;
            }
            if (!result.Trusted)
            {
                SignInError = "Apple didn't accept that code. Try again.";
                return;
            }
            await CompleteSignInAsync();
        }
        finally
        {
            IsSigningIn = false;
            IsBusy = false;
        }
    }

    public async Task CancelTwoFactorAsync()
    {
        if (IsSigningIn)
        {
            return;
        }
        if (_worker is not null)
        {
            await RestartWorkerAsync();
        }
        RequiresTwoFactor = false;
        IsAuthenticated = false;
        SignInError = "";
        NeedsSignIn = true;
    }

    private async Task CompleteSignInAsync()
    {
        RequiresTwoFactor = false;
        _isLoadingFirstSync = Lists.Count == 0;
        IsAuthenticated = true;
        NeedsSignIn = false;
        _settings.PasswordSaved = RememberPassword;
        await _settings.SaveAsync();
        OnPropertyChanged(nameof(HasSavedPassword));
        SignInProgressText = "Signed in. Loading your reminders...";
        try
        {
            await SyncAsync();
        }
        catch
        {
        }
        finally
        {
            _isLoadingFirstSync = false;
            NotifyAppVisibilityChanged();
        }
    }

    public async Task SyncAsync()
    {
        if (_sync is null)
        {
            throw new InvalidOperationException("Sign in before syncing.");
        }
        if (!await _updateGate.WaitAsync(0))
        {
            return;
        }
        IsBusy = true;
        var firstDownload = Lists.Count == 0;
        Status = firstDownload
            ? "Downloading your reminders. The first sync can take a few minutes..."
            : "Syncing...";
        if (firstDownload)
        {
            SignInProgressText = "Downloading your reminders from iCloud. The first sync can take a few minutes, so keep the app open.";
        }
        try
        {
            using var timeout = new CancellationTokenSource(
                firstDownload ? TimeSpan.FromMinutes(20) : TimeSpan.FromSeconds(90));
            SyncResult result;
            try
            {
                result = await _sync.SyncAsync(async cached =>
                {
                    // Each batch proves Apple is responding, so give the next one a fresh window.
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                    await RefreshCachedAsync();
                    if (_isLoadingFirstSync)
                    {
                        _isLoadingFirstSync = false;
                        NotifyAppVisibilityChanged();
                    }
                    Status = $"Loading older reminders... {cached:N0} so far.";
                }, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // The worker is still busy with the abandoned request, so start a fresh one.
                await RestartWorkerAsync();
                IsAuthenticated = false;
                HasSyncError = true;
                Status = "Apple took too long to respond. Sync will retry.";
                return;
            }
            await RefreshCachedAsync();
            HasSyncError = false;
            Status = result.Conflicts > 0
                ? $"Synced with {result.Conflicts} conflict(s) needing review."
                : $"Synced {result.Downloaded:N0} reminders at {result.CompletedUtc.ToLocalTime():t}.";
        }
        catch (ReauthenticationRequiredException error)
        {
            HasSyncError = true;
            IsAuthenticated = false;
            RequiresTwoFactor = false;
            NeedsSignIn = true;
            SignInError = "Your Apple sign-in expired. Sign in again to keep syncing.";
            Status = error.Message;
            throw;
        }
        catch (Exception error)
        {
            HasSyncError = true;
            Status = error.Message;
            throw;
        }
        finally
        {
            IsBusy = false;
            _updateGate.Release();
        }
    }

    public Task RefreshConnectionAsync() =>
        IsAuthenticated ? SyncAsync() : ConnectAsync(null, useStored: true, interactive: false);

    public bool CanRefreshConnection =>
        _worker is not null && !RequiresTwoFactor && !NeedsSignIn && !IsSigningIn;

    public async Task SetViewFilterAsync(string filter)
    {
        if (string.Equals(filter, "Today", StringComparison.Ordinal))
        {
            _selectedWeekDate = null;
        }
        _viewFilter = filter;
        NotifyFilterStateChanged();
        await RefreshFilteredAsync();
    }

    public async Task SelectWeekDayAsync(DateTime date)
    {
        _selectedWeekDate = date.Date;
        _viewFilter = "Today";
        NotifyFilterStateChanged();
        await RefreshFilteredAsync();
    }

    public void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    public void ClearEditorDueDate()
    {
        EditorDate = null;
        EditorTime = null;
        EditorAllDay = false;
    }

    private void NotifyFilterStateChanged()
    {
        OnPropertyChanged(nameof(ActiveHeaderDate));
        OnPropertyChanged(nameof(DayAbbreviation));
        OnPropertyChanged(nameof(DayNumber));
        OnPropertyChanged(nameof(LongDate));
        OnPropertyChanged(nameof(ShortHeaderDate));
        OnPropertyChanged(nameof(ViewTitle));
        OnPropertyChanged(nameof(ViewSubtitle));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(QuickAddPlaceholder));
        OnPropertyChanged(nameof(LaterSectionTitle));
        OnPropertyChanged(nameof(IsTodayView));
        OnPropertyChanged(nameof(IsScheduledView));
        OnPropertyChanged(nameof(IsFlaggedView));
        OnPropertyChanged(nameof(IsCompletedView));
        OnPropertyChanged(nameof(IsAllListView));
        OnPropertyChanged(nameof(IsActiveListVisible));
        OnPropertyChanged(nameof(IsCompletedSectionVisible));
        OnPropertyChanged(nameof(ShowCompletedHeaderToggle));
        OnPropertyChanged(nameof(ShowCompletedButtonText));
        OnPropertyChanged(nameof(CompletedSectionTitle));
    }

    public async Task QuickAddAsync()
    {
        if (_repository is null)
        {
            throw new InvalidOperationException("Sign in before adding a reminder.");
        }
        var targetList = SelectedList ?? Lists.FirstOrDefault()
            ?? throw new InvalidOperationException("Choose a list before adding a reminder.");

        var title = QuickAddTitle.Trim();
        if (title.Length == 0)
        {
            throw new ArgumentException("Enter a title.");
        }
        var now = DateTimeOffset.UtcNow;
        var defaultDue = new DateTimeOffset(
            ActiveHeaderDate.AddHours(17),
            TimeZoneInfo.Local.GetUtcOffset(ActiveHeaderDate.AddHours(17)));
        var item = new ReminderItem
        {
            Id = "local/" + Guid.NewGuid().ToString("N"),
            ListId = targetList.Id,
            ListTitle = targetList.Title,
            Title = title,
            DueUtc = defaultDue,
            ModifiedUtc = now,
            Flagged = IsFlaggedView,
            IsPending = true
        };
        await _repository.EnqueueAsync(new PendingMutation(
            Guid.NewGuid().ToString("N"),
            MutationKind.Create,
            item.Id,
            item,
            null,
            MutationState.Pending,
            null,
            now));
        QuickAddTitle = "";
        Status = "Added to your plan.";
        await RefreshFilteredAsync();
    }

    public async Task SaveSelectedAsync()
    {
        if (_repository is null || _selectedReminder is null ||
            !ReminderRules.SupportsEditing(_selectedReminder))
        {
            throw new InvalidOperationException("Select a supported reminder to edit.");
        }
        var updated = _selectedReminder.Copy();
        updated.Title = EditorTitle.Trim();
        updated.Notes = EditorNotes;
        updated.Priority = EditorPriority;
        updated.Flagged = EditorFlagged;
        updated.AllDay = EditorAllDay;
        updated.Completed = EditorCompleted;
        updated.DueUtc = CombineDue(EditorDate, EditorTime, EditorAllDay);
        updated.ModifiedUtc = DateTimeOffset.UtcNow;
        if (updated.Title.Length == 0)
        {
            throw new ArgumentException("A reminder title is required.");
        }
        await EnqueueExistingAsync(updated, MutationKind.Update);
        SelectReminder(Reminders.FirstOrDefault(r => r.Id == updated.Id));
    }

    public async Task ToggleCompletedAsync(ReminderItem reminder)
    {
        if (!ReminderRules.SupportsEditing(reminder) ||
            _completingReminders.ContainsKey(reminder.Id))
        {
            return;
        }
        var updated = reminder.Copy();
        updated.Completed = !updated.Completed;
        updated.ModifiedUtc = DateTimeOffset.UtcNow;
        if (!updated.Completed)
        {
            await EnqueueExistingAsync(updated, MutationKind.Update);
            return;
        }

        _completingReminders.Add(reminder.Id, reminder);
        reminder.IsCompleting = true;
        try
        {
            await EnqueueExistingAsync(updated, MutationKind.Update, refresh: false);
            if (_selectedReminder?.Id == reminder.Id)
            {
                SelectReminder(null);
            }
            await Task.Delay(800);
        }
        finally
        {
            _completingReminders.Remove(reminder.Id);
            try
            {
                await RefreshFilteredAsync();
            }
            finally
            {
                reminder.IsCompleting = false;
            }
        }
    }

    public async Task SaveInlineAsync(ReminderItem reminder)
    {
        if (_repository is null || !ReminderRules.SupportsEditing(reminder))
        {
            return;
        }
        var updated = reminder.Copy();
        updated.Title = reminder.Title.Trim();
        updated.Notes = reminder.Notes ?? "";
        updated.ModifiedUtc = DateTimeOffset.UtcNow;
        if (updated.Title.Length == 0)
        {
            throw new ArgumentException("A reminder title is required.");
        }
        await EnqueueExistingAsync(updated, MutationKind.Update);
    }

    public Task SetInlineDateAsync(ReminderItem reminder, string preset)
    {
        var today = DateTimeOffset.Now.Date;
        return SetInlineDateAsync(reminder, preset switch
        {
            "Today" => today,
            "Tomorrow" => today.AddDays(1),
            "NextWeek" => today.AddDays(7),
            "Clear" => (DateTime?)null,
            _ => throw new ArgumentOutOfRangeException(nameof(preset))
        });
    }

    public async Task SetInlineDateAsync(ReminderItem reminder, DateTime? date)
    {
        if (!ReminderRules.SupportsEditing(reminder))
        {
            return;
        }
        reminder = reminder.Copy();
        var existingTime = reminder.DueUtc is { } due && !reminder.AllDay
            ? due.ToLocalTime().TimeOfDay
            : TimeSpan.FromHours(10);

        var targetDate = date?.Date;

        if (targetDate is null)
        {
            reminder.DueUtc = null;
            reminder.AllDay = false;
        }
        else
        {
            var localDt = reminder.AllDay
                ? targetDate.Value
                : targetDate.Value.Add(existingTime);
            reminder.DueUtc = new DateTimeOffset(
                localDt,
                TimeZoneInfo.Local.GetUtcOffset(localDt));
        }
        await SaveInlineAsync(reminder);
    }

    public async Task SetInlineTimeAsync(ReminderItem reminder, string timeOption)
    {
        if (!ReminderRules.SupportsEditing(reminder))
        {
            return;
        }
        reminder = reminder.Copy();
        var baseDate = reminder.DueUtc?.ToLocalTime().Date ?? DateTimeOffset.Now.Date;
        if (string.Equals(timeOption, "AllDay", StringComparison.OrdinalIgnoreCase))
        {
            reminder.AllDay = true;
            reminder.DueUtc = new DateTimeOffset(
                baseDate,
                TimeZoneInfo.Local.GetUtcOffset(baseDate));
        }
        else if (TimeSpan.TryParse(timeOption, out var parsedTime))
        {
            reminder.AllDay = false;
            var localDt = baseDate.Add(parsedTime);
            reminder.DueUtc = new DateTimeOffset(
                localDt,
                TimeZoneInfo.Local.GetUtcOffset(localDt));
        }
        await SaveInlineAsync(reminder);
    }

    public async Task ToggleInlineFlagAsync(ReminderItem reminder)
    {
        if (!ReminderRules.SupportsEditing(reminder))
        {
            return;
        }
        reminder = reminder.Copy();
        reminder.Flagged = !reminder.Flagged;
        await SaveInlineAsync(reminder);
    }

    public async Task DeleteReminderAsync(ReminderItem reminder)
    {
        if (_selectedReminder?.Id == reminder.Id)
        {
            SelectReminder(null);
        }
        await EnqueueExistingAsync(reminder.Copy(), MutationKind.Delete);
    }

    public async Task DeleteSelectedAsync()
    {
        if (_selectedReminder is null)
        {
            return;
        }
        await EnqueueExistingAsync(_selectedReminder.Copy(), MutationKind.Delete);
        SelectReminder(null);
    }

    public async Task ResolveKeepRemoteAsync()
    {
        if (_repository is null || _selectedReminder is null)
        {
            return;
        }
        var mutation = (await _repository.GetPendingMutationsAsync())
            .LastOrDefault(item => item.ReminderId == _selectedReminder.Id);
        if (mutation is null)
        {
            return;
        }
        await _repository.RemoveMutationAsync(mutation.Id);
        SelectReminder(null);
        await SyncAsync();
    }

    public async Task ResolveReapplyAsync()
    {
        if (_repository is null || _selectedReminder is null ||
            _selectedReminder.Id.StartsWith("local/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "An ambiguous create must be resolved by refreshing and checking Apple Reminders.");
        }
        var local = _selectedReminder.Copy();
        var mutation = (await _repository.GetPendingMutationsAsync())
            .LastOrDefault(item => item.ReminderId == local.Id);
        if (mutation is null)
        {
            return;
        }
        await _repository.RemoveMutationAsync(mutation.Id);
        await SyncAsync();
        var remote = await _repository.GetReminderAsync(local.Id);
        if (remote is null)
        {
            throw new InvalidOperationException("The reminder no longer exists remotely.");
        }
        remote.Title = local.Title;
        remote.Notes = local.Notes;
        remote.Completed = local.Completed;
        remote.DueUtc = local.DueUtc;
        remote.AllDay = local.AllDay;
        remote.Priority = local.Priority;
        remote.Flagged = local.Flagged;
        await EnqueueExistingAsync(remote, MutationKind.Update);
    }

    public void ToggleReminderSelection(ReminderItem reminder)
    {
        if (_selectedReminder?.Id == reminder.Id)
        {
            SelectReminder(null);
        }
        else
        {
            SelectReminder(reminder);
        }
    }

    public void SelectReminder(ReminderItem? reminder)
    {
        _selectedReminder = reminder;
        foreach (var item in ActiveReminders)
        {
            item.IsSelected = reminder is not null &&
                string.Equals(item.Id, reminder.Id, StringComparison.Ordinal);
        }
        EditorTitle = reminder?.Title ?? "";
        EditorNotes = reminder?.Notes ?? "";
        EditorPriority = reminder?.Priority ?? 0;
        EditorFlagged = reminder?.Flagged ?? false;
        EditorAllDay = reminder?.AllDay ?? false;
        EditorCompleted = reminder?.Completed ?? false;
        EditorDate = reminder?.DueUtc?.ToLocalTime();
        EditorTime = reminder?.DueUtc?.ToLocalTime().TimeOfDay;
        OnPropertyChanged(nameof(SelectedReminder));
        OnPropertyChanged(nameof(CanEditSelected));
        OnPropertyChanged(nameof(HasSelected));
        OnPropertyChanged(nameof(HasSelectedConflict));
        OnPropertyChanged(nameof(IsSelectedReadOnly));
    }

    public async Task NotifyDueAsync(
        DateTimeOffset since,
        Func<ReminderItem, Task> notify,
        CancellationToken cancellationToken = default)
    {
        if (_repository is null)
        {
            return;
        }
        foreach (var reminder in await _repository.GetRemindersAsync(cancellationToken: cancellationToken))
        {
            if (!ReminderRules.IsNotificationEligible(reminder, DateTimeOffset.UtcNow) ||
                reminder.DueUtc <= since ||
                await _repository.WasNotifiedAsync(
                    reminder.Id, reminder.DueUtc!.Value, cancellationToken))
            {
                continue;
            }
            await notify(reminder);
            await _repository.MarkNotifiedAsync(
                reminder.Id, reminder.DueUtc.Value, cancellationToken);
        }
    }

    public async Task SignOutAsync()
    {
        if (_repository is not null &&
            (await _repository.GetPendingMutationsAsync()).Count > 0)
        {
            throw new InvalidOperationException(
                "Resolve queued edits and conflicts before signing out.");
        }
        if (_worker is not null)
        {
            await _worker.ForgetAsync();
        }
        if (_worker is not null)
        {
            await _worker.DisposeAsync();
            _worker = null;
        }
        _sync = null;
        IsAuthenticated = false;
        RequiresTwoFactor = false;
        _repository = null;
        if (_activeAccount is not null)
        {
            Directory.Delete(AppPaths.AccountDirectory(_activeAccount), recursive: true);
        }
        _activeAccount = null;
        _settings.Username = null;
        _settings.RememberPassword = true;
        _settings.PasswordSaved = false;
        await _settings.SaveAsync();
        Account = "";
        RememberPassword = true;
        NeedsSignIn = false;
        SignInError = "";
        OnPropertyChanged(nameof(HasSavedPassword));
        Lists.Clear();
        Reminders.Clear();
        SelectReminder(null);
        NotifyAppVisibilityChanged();
        Status = "Signed out. The remembered password, session, and local cache were removed.";
    }

    public async ValueTask DisposeAsync()
    {
        if (_worker is not null)
        {
            await _worker.DisposeAsync();
        }
        _updateGate.Dispose();
    }

    private async Task InitializeAccountStorageAsync(string username)
    {
        var normalized = username.Trim().ToLowerInvariant();
        if (_repository is not null &&
            string.Equals(_activeAccount, normalized, StringComparison.Ordinal))
        {
            return;
        }
        if (_worker is not null)
        {
            await _worker.DisposeAsync();
        }
        var repository = new SqliteReminderRepository(AppPaths.DatabasePath(username));
        await repository.InitializeAsync();
        _repository = repository;
        _worker = new JsonLinesCloudWorker();
        _sync = new SyncService(repository, _worker);
        _activeAccount = normalized;
    }

    private async Task ConnectAsync(string? password, bool useStored, bool interactive)
    {
        if (_worker is null || IsSigningIn)
        {
            return;
        }
        IsSigningIn = true;
        IsBusy = true;
        SignInError = "";
        SignInProgressText = "Contacting Apple... The first sign-in can take up to a minute.";
        Status = "Signing in to Apple...";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            ConnectionResult result;
            try
            {
                result = await _worker.ConnectAsync(
                    Account.Trim(), password, useStored, RememberPassword, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // The worker handles one request at a time, so a stuck call would block the next sign-in.
                await RestartWorkerAsync();
                HasSyncError = true;
                IsAuthenticated = false;
                SignInError = "Apple didn't respond in time. Check your internet connection and try again.";
                Status = Lists.Count > 0
                    ? "Cached reminders ready. Apple sync will retry."
                    : SignInError;
                return;
            }
            if (result.Trusted)
            {
                await CompleteSignInAsync();
            }
            else if (result.RequiresTwoFactor)
            {
                IsAuthenticated = false;
                RequiresTwoFactor = true;
                NeedsSignIn = true;
                Status = "Enter the code from your Apple device.";
            }
            else
            {
                IsAuthenticated = false;
                SignInError = result.Message ?? "Apple didn't finish signing you in. Try again.";
                Status = SignInError;
            }
        }
        catch (ReauthenticationRequiredException error)
        {
            HasSyncError = true;
            IsAuthenticated = false;
            RequiresTwoFactor = false;
            NeedsSignIn = true;
            if (useStored && !interactive)
            {
                SignInError = "Sign in again to keep syncing your reminders.";
            }
            else
            {
                SignInError = FriendlySignInError(error.Message, useStored);
            }
            if (useStored)
            {
                _settings.PasswordSaved = false;
                OnPropertyChanged(nameof(HasSavedPassword));
            }
            Status = SignInError;
        }
        catch (Exception error)
        {
            HasSyncError = true;
            IsAuthenticated = false;
            SignInError = FriendlySignInError(error.Message, useStored);
            Status = Lists.Count > 0 ? $"Cached reminders ready. {SignInError}" : SignInError;
        }
        finally
        {
            IsSigningIn = false;
            IsBusy = false;
        }
    }

    private static string FriendlySignInError(string message, bool useStored) =>
        message switch
        {
            "No remembered password is available." =>
                "There's no saved password on this PC. Enter your password to sign in.",
            _ when message.Contains("trusted iCloud session", StringComparison.Ordinal) =>
                useStored
                    ? "Apple didn't accept the saved password. Enter your password to sign in."
                    : "Apple didn't accept that email and password. Check them and try again.",
            _ => message
        };

    private async Task RestartWorkerAsync()
    {
        if (_worker is not null)
        {
            await _worker.DisposeAsync();
            _worker = null;
            _sync = null;
        }
        if (_repository is not null)
        {
            _worker = new JsonLinesCloudWorker();
            _sync = new SyncService(_repository, _worker);
        }
        RequiresTwoFactor = false;
    }

    private async Task EnqueueExistingAsync(
        ReminderItem item, MutationKind kind, bool refresh = true)
    {
        if (_repository is null)
        {
            throw new InvalidOperationException("Local storage is not available.");
        }
        var isLocalDraft = item.Id.StartsWith("local/", StringComparison.Ordinal);
        if (!isLocalDraft && item.RemoteTag is null)
        {
            throw new InvalidOperationException("The remote revision is unavailable.");
        }
        item.ModifiedUtc = DateTimeOffset.UtcNow;
        await _repository.EnqueueAsync(new PendingMutation(
            Guid.NewGuid().ToString("N"),
            kind,
            item.Id,
            item,
            isLocalDraft ? null : item.RemoteTag,
            MutationState.Pending,
            null,
            DateTimeOffset.UtcNow));
        if (refresh)
        {
            await RefreshFilteredAsync();
        }
        Status = kind == MutationKind.Delete
            ? "Reminder removed."
            : "Saved locally. Waiting to sync.";
    }

    private async Task RefreshCachedAsync()
    {
        if (_repository is null)
        {
            return;
        }
        var lists = await _repository.GetListsAsync();
        Lists.Clear();
        foreach (var item in lists)
        {
            Lists.Add(item);
        }
        if (SelectedList is not null)
        {
            SelectedList = Lists.FirstOrDefault(item => item.Id == SelectedList.Id)
                ?? Lists.FirstOrDefault();
        }
        else
        {
            SelectedList = Lists.FirstOrDefault();
        }
        await RefreshFilteredAsync();
        NotifyAppVisibilityChanged();
    }

    private async Task RefreshFilteredAsync()
    {
        if (_repository is null)
        {
            return;
        }
        var all = (await _repository.GetRemindersAsync(SelectedList?.Id))
            .Select(item => _completingReminders.GetValueOrDefault(item.Id) ?? item)
            .ToList();
        var listTitle = SelectedList?.Title ?? "Reminders";
        foreach (var reminder in all)
        {
            reminder.ListTitle = listTitle;
        }

        var localToday = DateTimeOffset.Now.Date;
        var targetDate = _selectedWeekDate ?? localToday;
        var selectedId = _selectedReminder?.Id;

        var activeAll = all.Where(item => !item.Completed && !item.Deleted).ToList();
        TodayCount = activeAll.Count(item =>
            item.DueUtc is { } due && due.ToLocalTime().Date <= localToday);
        ScheduledCount = activeAll.Count(item => item.DueUtc is not null);
        FlaggedCount = activeAll.Count(item => item.Flagged);

        var recentCompleted = all.Count(item =>
            item.Completed &&
            !item.Deleted &&
            ((item.DueUtc is { } due && due.ToLocalTime().Date == localToday) ||
             (item.ModifiedUtc is { } mod && mod.ToLocalTime().Date >= localToday.AddDays(-2))));
        CompletedCount = recentCompleted;
        TotalTodayGoal = Math.Max(1, CompletedCount + TodayCount);

        var tomorrowCount = activeAll.Count(item =>
            item.DueUtc is { } due && due.ToLocalTime().Date == localToday.AddDays(1));
        TomorrowCount = tomorrowCount > 0
            ? tomorrowCount
            : activeAll.Count(item => item.DueUtc is { } due && due.ToLocalTime().Date > localToday);

        RebuildWeekStrip(localToday, targetDate);

        var query = SearchText.Trim();
        bool MatchesSearch(ReminderItem item) =>
            query.Length == 0 ||
            item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            item.Notes.Contains(query, StringComparison.OrdinalIgnoreCase);

        var activeFiltered = all.Where(item =>
            !item.Deleted &&
            !item.Completed &&
            MatchesSearch(item) &&
            (_viewFilter switch
            {
                "Today" => _selectedWeekDate is not null
                    ? (item.DueUtc is { } d && d.ToLocalTime().Date == targetDate)
                    : (item.DueUtc is { } due && due.ToLocalTime().Date <= localToday),
                "Scheduled" => item.DueUtc is not null,
                "Flagged" => item.Flagged,
                "Completed" => false,
                _ => true
            }))
            .OrderBy(item => item.DueUtc is null)
            .ThenByDescending(item => _viewFilter == "Today"
                ? (item.DueUtc?.ToLocalTime().Date ?? DateTime.MinValue)
                : DateTime.MinValue)
            .ThenBy(item => item.DueUtc)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToList();

        var completedFiltered = all.Where(item =>
            !item.Deleted &&
            item.Completed &&
            MatchesSearch(item) &&
            (_viewFilter switch
            {
                "Today" => (item.ModifiedUtc is { } mod && mod.ToLocalTime().Date >= localToday.AddDays(-2)) ||
                           (item.DueUtc is { } due && due.ToLocalTime().Date == localToday),
                "Scheduled" => item.DueUtc is not null &&
                               ((item.ModifiedUtc is { } mod && mod.ToLocalTime().Date >= localToday.AddDays(-7)) ||
                                item.DueUtc.Value.ToLocalTime().Date >= localToday.AddDays(-7)),
                "Flagged" => item.Flagged,
                "Completed" => true,
                _ => (item.ModifiedUtc is { } mod && mod.ToLocalTime().Date >= localToday.AddDays(-7)) ||
                     (item.DueUtc is { } due && due.ToLocalTime().Date >= localToday.AddDays(-7))
            }))
            .OrderByDescending(item => item.ModifiedUtc ?? item.DueUtc ?? DateTimeOffset.MinValue)
            .Take(_viewFilter == "Completed" ? 100 : 25)
            .ToList();

        ActiveReminders.Clear();
        foreach (var item in activeFiltered)
        {
            item.IsSelected = selectedId is not null &&
                string.Equals(item.Id, selectedId, StringComparison.Ordinal);
            ActiveReminders.Add(item);
        }

        CompletedReminders.Clear();
        foreach (var item in completedFiltered)
        {
            CompletedReminders.Add(item);
        }

        Reminders.Clear();
        foreach (var item in activeFiltered)
        {
            Reminders.Add(item);
        }
        foreach (var item in completedFiltered)
        {
            Reminders.Add(item);
        }

        if (selectedId is not null)
        {
            var matched = ActiveReminders.FirstOrDefault(item =>
                string.Equals(item.Id, selectedId, StringComparison.Ordinal));
            _selectedReminder = matched;
        }

        UpNextReminders.Clear();
        LaterReminders.Clear();
        foreach (var item in activeFiltered.Take(2))
        {
            UpNextReminders.Add(item);
        }
        foreach (var item in activeFiltered.Skip(2))
        {
            LaterReminders.Add(item);
        }

        OnPropertyChanged(nameof(TodayCount));
        OnPropertyChanged(nameof(TodayCountText));
        OnPropertyChanged(nameof(ScheduledCount));
        OnPropertyChanged(nameof(FlaggedCount));
        OnPropertyChanged(nameof(CompletedCount));
        OnPropertyChanged(nameof(TotalTodayGoal));
        OnPropertyChanged(nameof(TomorrowCount));
        OnPropertyChanged(nameof(CompletionPercent));
        OnPropertyChanged(nameof(ProgressRatioText));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(UpNextCountText));
        OnPropertyChanged(nameof(LaterCountText));
        OnPropertyChanged(nameof(WeekSummaryText));
        OnPropertyChanged(nameof(TomorrowSummaryText));
        OnPropertyChanged(nameof(FocusHeadlineText));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(ShowCompletedButtonText));
        OnPropertyChanged(nameof(CompletedSectionTitle));
        OnPropertyChanged(nameof(HasCompletedReminders));
        OnPropertyChanged(nameof(HasNoCompletedReminders));
        OnPropertyChanged(nameof(HasNoActiveReminders));
        OnPropertyChanged(nameof(IsCompletedSectionVisible));
    }

    private void RebuildWeekStrip(DateTime localToday, DateTime selectedDate)
    {
        var diff = ((int)localToday.DayOfWeek + 6) % 7;
        var monday = localToday.AddDays(-diff);
        WeekDays.Clear();
        for (var i = 0; i < 7; i++)
        {
            var day = monday.AddDays(i);
            WeekDays.Add(new WeekDayItem(
                day,
                day.ToString("ddd").ToUpperInvariant(),
                day.Day.ToString(),
                day.Date == selectedDate.Date));
        }
    }

    private DateTimeOffset? CombineDue(
        DateTimeOffset? date,
        TimeSpan? time,
        bool allDay)
    {
        if (date is null)
        {
            return null;
        }
        var local = date.Value.LocalDateTime.Date;
        var actual = allDay
            ? local
            : local.Add(time ?? TimeSpan.FromHours(9));
        return new DateTimeOffset(actual, TimeZoneInfo.Local.GetUtcOffset(actual));
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
