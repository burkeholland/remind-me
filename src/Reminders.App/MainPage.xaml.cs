using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Reminders.Core;
using Windows.Graphics.Imaging;
using Windows.System;

namespace Reminders_App;

public sealed partial class MainPage : Page
{
    private readonly DispatcherTimer _syncTimer = new()
    {
        Interval = TimeSpan.FromSeconds(60)
    };
    private DateTimeOffset _notificationBaseline = DateTimeOffset.UtcNow;

    public MainViewModel ViewModel { get; } = new();
    public NotificationService Notifications { get; } = new();

    public MainPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
        Loaded += MainPage_Loaded;
        Unloaded += MainPage_Unloaded;
        _syncTimer.Tick += SyncTimer_Tick;
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(MainViewModel.ViewTitle)
                or nameof(MainViewModel.HeaderSubtitle)
                or nameof(MainViewModel.ShowCompletedButtonText)
                or nameof(MainViewModel.ShowCompletedHeaderToggle))
            {
                DispatcherQueue.TryEnqueue(UpdateSheetHeaderLayout);
            }
            else if (args.PropertyName is nameof(MainViewModel.CompletedSectionTitle))
            {
                DispatcherQueue.TryEnqueue(UpdateCompletedHeaderLayout);
            }
        };
    }

    private async void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        await RunAsync(() =>
        {
            Notifications.Initialize();
            return ViewModel.InitializeAsync();
        });
        _syncTimer.Start();
    }

    private async void MainPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _syncTimer.Stop();
        await ViewModel.DisposeAsync();
    }

    private async void SyncTimer_Tick(object? sender, object e)
    {
        var now = DateTimeOffset.UtcNow;
        if (!ViewModel.CanRefreshConnection || ViewModel.IsBusy)
        {
            return;
        }
        try
        {
            await ViewModel.RefreshConnectionAsync();
            await ViewModel.NotifyDueAsync(
                _notificationBaseline,
                Notifications.NotifyAsync);
            _notificationBaseline = now;
        }
        catch
        {
        }
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e) => await SignInAsync();

    private async void AccountPassword_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await SignInAsync();
        }
    }

    private async Task SignInAsync()
    {
        await RunAsync(() => ViewModel.SignInAsync(AccountPassword.Password));
        AfterSignInStep();
    }

    private async void StoredPassword_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(ViewModel.UseStoredPasswordAsync);
        AfterSignInStep();
    }

    private void AfterSignInStep()
    {
        if (ViewModel.RequiresTwoFactor)
        {
            VerificationCode.Text = "";
            VerificationCode.Focus(FocusState.Programmatic);
        }
        else if (ViewModel.IsAuthenticated)
        {
            AccountPassword.Password = "";
        }
    }

    private async void VerifyCode_Click(object sender, RoutedEventArgs e) => await VerifyCodeAsync();

    private async void VerificationCode_TextChanged(object sender, TextChangedEventArgs e)
    {
        var digits = new string(VerificationCode.Text.Where(char.IsAsciiDigit).ToArray());
        if (digits != VerificationCode.Text)
        {
            VerificationCode.Text = digits;
            VerificationCode.SelectionStart = digits.Length;
            return;
        }
        if (digits.Length == 6 && !ViewModel.IsSigningIn)
        {
            await VerifyCodeAsync();
        }
    }

    private async Task VerifyCodeAsync()
    {
        await RunAsync(() => ViewModel.VerifyTwoFactorAsync(VerificationCode.Text));
        if (ViewModel.RequiresTwoFactor)
        {
            VerificationCode.SelectAll();
            VerificationCode.Focus(FocusState.Programmatic);
        }
        else
        {
            VerificationCode.Text = "";
            AfterSignInStep();
        }
    }

    private async void StartOver_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(ViewModel.CancelTwoFactorAsync);
        VerificationCode.Text = "";
        AccountPassword.Focus(FocusState.Programmatic);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(ViewModel.RefreshConnectionAsync);

    private async void QuickAdd_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(ViewModel.QuickAddAsync);

    public Task SetAlwaysOnTopAsync(bool enabled) =>
        RunAsync(() => ViewModel.SetAlwaysOnTopAsync(enabled));

    private void NavigationPane_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SidebarContentBorder.MaxHeight = Math.Max(0, e.NewSize.Height);
    }

    private void MainSheet_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSheetHeaderLayout();

    // Picks the roomiest header arrangement that fits: one row, subtitle under the title, or fully stacked.
    private void UpdateSheetHeaderLayout()
    {
        var width = MainSheet.ActualWidth;
        if (width <= 0)
        {
            return;
        }
        const double subtitleGap = 16;
        const double actionsGap = 24;
        var padding = width < 600 ? new Thickness(20) : new Thickness(36, 28, 36, 24);
        MainSheet.Padding = padding;
        var inner = width - padding.Left - padding.Right - MainSheet.BorderThickness.Left - MainSheet.BorderThickness.Right;

        var unbounded = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        SheetTitle.Measure(unbounded);
        SheetSubtitle.Measure(unbounded);
        SheetActions.Measure(unbounded);
        var title = SheetTitle.DesiredSize.Width;
        var subtitle = SheetSubtitle.DesiredSize.Width;
        var actions = SheetActions.DesiredSize.Width;

        var stackActions = Math.Max(title, subtitle) + actionsGap + actions > inner;
        var headingRoom = stackActions ? inner : inner - actions - actionsGap;
        var stackSubtitle = title + subtitleGap + subtitle > headingRoom;

        SheetHeading.ColumnSpacing = stackSubtitle ? 0 : subtitleGap;
        Grid.SetRow(SheetSubtitle, stackSubtitle ? 1 : 0);
        Grid.SetColumn(SheetSubtitle, stackSubtitle ? 0 : 1);
        Grid.SetColumnSpan(SheetTitle, stackSubtitle ? 2 : 1);
        Grid.SetColumnSpan(SheetSubtitle, stackSubtitle ? 2 : 1);
        SheetSubtitle.Margin = new Thickness(0, 0, 0, stackSubtitle ? 0 : 5);

        Grid.SetColumnSpan(SheetHeading, stackActions ? 2 : 1);
        Grid.SetRow(SheetActions, stackActions ? 1 : 0);
        Grid.SetColumn(SheetActions, stackActions ? 0 : 1);
        Grid.SetColumnSpan(SheetActions, stackActions ? 2 : 1);
        SheetActions.HorizontalAlignment = stackActions ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        SheetActions.Margin = new Thickness(0, stackActions ? 14 : 0, 0, 0);
    }

    private void SignInLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 760;
        SignInBrand.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(SignInForm, narrow ? 0 : 1);
        Grid.SetColumnSpan(SignInForm, narrow ? 2 : 1);
    }

    private void CompletedHeader_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateCompletedHeaderLayout();

    private void UpdateCompletedHeaderLayout()
    {
        var width = CompletedHeader.ActualWidth;
        if (width <= 0)
        {
            return;
        }
        var unbounded = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        CompletedHeaderTitle.Measure(unbounded);
        CompletedHeaderHint.Measure(unbounded);
        var stack = CompletedHeaderTitle.DesiredSize.Width + 12 + CompletedHeaderHint.DesiredSize.Width > width;
        CompletedHeader.ColumnSpacing = stack ? 0 : 12;
        Grid.SetRow(CompletedHeaderHint, stack ? 1 : 0);
        Grid.SetColumn(CompletedHeaderHint, stack ? 0 : 1);
        // When stacked, indent the hint so it lines up with the title words rather than the ▾ glyph.
        var indent = 0d;
        if (stack)
        {
            TextBlock Probe(string text) => new()
            {
                Text = text,
                FontFamily = CompletedHeaderTitle.FontFamily,
                FontSize = CompletedHeaderTitle.FontSize,
                FontWeight = CompletedHeaderTitle.FontWeight,
                CharacterSpacing = CompletedHeaderTitle.CharacterSpacing
            };
            var title = CompletedHeaderTitle.Text ?? string.Empty;
            var words = title.TrimStart('▾', ' ');
            var full = Probe(title);
            var rest = Probe(words);
            full.Measure(unbounded);
            rest.Measure(unbounded);
            indent = Math.Max(0, full.DesiredSize.Width - rest.DesiredSize.Width);
        }
        CompletedHeaderHint.Margin = new Thickness(indent, stack ? 2 : 0, 0, 0);
    }

    private void RowTitleGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid grid || grid.FindName("RowBadges") is not StackPanel badges)
        {
            return;
        }
        var narrow = e.NewSize.Width < 300;
        var hasBadge = badges.Children.Any(child => child.Visibility == Visibility.Visible);
        Grid.SetRow(badges, narrow ? 1 : 0);
        Grid.SetColumn(badges, narrow ? 0 : 1);
        badges.HorizontalAlignment = HorizontalAlignment.Left;
        badges.Margin = new Thickness(0, narrow && hasBadge ? 4 : 0, 0, 0);
    }

    private void InlineActions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid grid)
        {
            return;
        }
        var narrow = e.NewSize.Width < 440;
        grid.RowSpacing = narrow ? 8 : 0;
        grid.ColumnSpacing = narrow ? 0 : 8;
        grid.ColumnDefinitions[0].Width = narrow ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        grid.ColumnDefinitions[1].Width = narrow ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        grid.ColumnDefinitions[2].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        grid.ColumnDefinitions[3].Width = narrow ? new GridLength(0) : GridLength.Auto;
        for (var index = 0; index < grid.Children.Count; index++)
        {
            var child = (FrameworkElement)grid.Children[index];
            Grid.SetRow(child, narrow ? index / 2 : 0);
            Grid.SetColumn(child, narrow ? index % 2 : index);
            child.HorizontalAlignment = narrow
                ? HorizontalAlignment.Stretch
                : index == grid.Children.Count - 1 ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            child.Margin = narrow
                ? new Thickness(index % 2 == 0 ? 0 : 4, 0, index % 2 == 0 ? 4 : 0, 0)
                : new Thickness(0);
        }
    }

    private void CompletedRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid grid)
        {
            return;
        }
        var narrow = e.NewSize.Width < 480;
        Grid.SetColumnSpan((FrameworkElement)grid.Children[1], narrow ? 2 : 1);
        var status = (FrameworkElement)grid.Children[2];
        Grid.SetRow(status, narrow ? 1 : 0);
        Grid.SetColumn(status, narrow ? 1 : 2);
        status.Margin = new Thickness(0, narrow ? 2 : 0, 0, 0);
    }

    public void ToggleSidebar() => NavigationPane.IsPaneOpen = !NavigationPane.IsPaneOpen;

    private void NavigationPane_PaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args)
    {
        SidebarContentBorder.Visibility = Visibility.Collapsed;
        UpdateSheetGap(false);
    }

    private void NavigationPane_PaneOpening(NavigationView sender, object args)
    {
        SidebarContentBorder.Visibility = Visibility.Visible;
        UpdateSheetGap(true);
    }

    private void NavigationPane_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        UpdateSheetGap(sender.IsPaneOpen, args.DisplayMode);
    }

    private void UpdateSheetGap(bool paneOpen, NavigationViewDisplayMode? mode = null)
    {
        var inline = (mode ?? NavigationPane.DisplayMode) == NavigationViewDisplayMode.Expanded;
        MainSheet.Margin = new Thickness(paneOpen && inline ? 14 : 0, 0, 0, 0);
    }

    private void CloseOverlaySidebar()
    {
        if (NavigationPane.DisplayMode is NavigationViewDisplayMode.Minimal or NavigationViewDisplayMode.Compact)
        {
            NavigationPane.IsPaneOpen = false;
        }
    }

    private async void QuickAddBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter &&
            sender is TextBox quickAddBox &&
            !string.IsNullOrWhiteSpace(quickAddBox.Text))
        {
            e.Handled = true;
            ViewModel.QuickAddTitle = quickAddBox.Text;
            await RunAsync(ViewModel.QuickAddAsync);
        }
    }

    private async void Today_Click(object sender, RoutedEventArgs e)
    {
        CloseOverlaySidebar();
        await RunAsync(() => ViewModel.SetViewFilterAsync("Today"));
    }

    private async void Scheduled_Click(object sender, RoutedEventArgs e)
    {
        CloseOverlaySidebar();
        await RunAsync(() => ViewModel.SetViewFilterAsync("Scheduled"));
    }

    private async void Flagged_Click(object sender, RoutedEventArgs e)
    {
        CloseOverlaySidebar();
        await RunAsync(() => ViewModel.SetViewFilterAsync("Flagged"));
    }

    private async void CompletedTile_Click(object sender, RoutedEventArgs e)
    {
        CloseOverlaySidebar();
        await RunAsync(() => ViewModel.SetViewFilterAsync("Completed"));
    }

    private async void AllList_Click(object sender, RoutedEventArgs e)
    {
        CloseOverlaySidebar();
        await RunAsync(() => ViewModel.SetViewFilterAsync("List"));
    }

    private async void UserListButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ReminderList list })
        {
            CloseOverlaySidebar();
            ViewModel.SelectedList = list;
            await RunAsync(() => ViewModel.SetViewFilterAsync("List"));
        }
    }

    private void ToggleShowCompleted_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ToggleShowCompleted();
        _ = CaptureSnapshotAsync();
    }

    private async void NewReminder_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(QuickAddBox.Text))
        {
            ViewModel.QuickAddTitle = QuickAddBox.Text;
            await RunAsync(ViewModel.QuickAddAsync);
        }
        else
        {
            QuickAddBox.Focus(FocusState.Programmatic);
        }
    }

    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush RowHoverBrush =
        new(Windows.UI.Color.FromArgb(255, 243, 245, 248));
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush RowIdleBrush =
        new(Microsoft.UI.Colors.Transparent);

    private void ReminderRow_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid row)
        {
            row.Background = RowHoverBrush;
        }
    }

    private void ReminderRow_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid row)
        {
            row.Background = RowIdleBrush;
        }
    }

    private void RowExpand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            ViewModel.ToggleReminderSelection(reminder);
            _ = CaptureSnapshotAsync();
        }
    }

    private async void InlineTitle_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            e.Handled = true;
            await RunAsync(() => ViewModel.SaveInlineAsync(reminder));
            ViewModel.SelectReminder(null);
        }
    }

    private async void InlineSave_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            if (ReminderRules.SupportsEditing(reminder))
            {
                await RunAsync(() => ViewModel.SaveInlineAsync(reminder));
            }
            ViewModel.SelectReminder(null);
        }
    }

    private async void InlineDateToday_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineDateAsync(reminder, "Today"));
        }
    }

    private async void InlineDateTomorrow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineDateAsync(reminder, "Tomorrow"));
        }
    }

    private async void InlineDateNextWeek_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineDateAsync(reminder, "NextWeek"));
        }
    }

    private async void InlineDateChoose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ReminderItem reminder })
        {
            return;
        }
        var calendar = new CalendarView
        {
            SelectionMode = CalendarViewSelectionMode.Single,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var initialDate = reminder.DueUtc?.ToLocalTime() ?? DateTimeOffset.Now;
        calendar.SetDisplayDate(initialDate);
        calendar.SelectedDates.Add(initialDate);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Choose a due date",
            Content = calendar,
            PrimaryButtonText = "Set date",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        calendar.SelectedDatesChanged += (_, _) =>
            dialog.IsPrimaryButtonEnabled = calendar.SelectedDates.Count == 1;
        if (await dialog.ShowAsync() == ContentDialogResult.Primary &&
            calendar.SelectedDates.Count == 1)
        {
            await RunAsync(() => ViewModel.SetInlineDateAsync(
                reminder, calendar.SelectedDates[0].Date));
        }
    }

    private async void InlineDateClear_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineDateAsync(reminder, "Clear"));
        }
    }

    private async void InlineTime0900_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineTimeAsync(reminder, "09:00"));
        }
    }

    private async void InlineTime1000_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineTimeAsync(reminder, "10:00"));
        }
    }

    private async void InlineTime1200_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineTimeAsync(reminder, "12:00"));
        }
    }

    private async void InlineTime1500_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineTimeAsync(reminder, "15:00"));
        }
    }

    private async void InlineTime1700_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineTimeAsync(reminder, "17:00"));
        }
    }

    private async void InlineTimeAllDay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.SetInlineTimeAsync(reminder, "AllDay"));
        }
    }

    private async void InlineFlag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.ToggleInlineFlagAsync(reminder));
        }
    }

    private async void InlineDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReminderItem reminder })
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Delete reminder?",
                Content = $"Delete \"{reminder.Title}\" from your reminders?",
                PrimaryButtonText = "Delete",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                await RunAsync(() => ViewModel.DeleteReminderAsync(reminder));
            }
        }
    }

    private async void Complete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ReminderItem reminder })
        {
            await RunAsync(() => ViewModel.ToggleCompletedAsync(reminder));
        }
    }

    private async void Account_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Signed in as {ViewModel.Account}",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        panel.Children.Add(new TextBlock
        {
            Text = ViewModel.Status,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255, 125, 135, 154)),
            TextWrapping = TextWrapping.WrapWholeWords
        });
        var showCompletedBox = new CheckBox
        {
            Content = "Show completed reminders in list view",
            IsChecked = ViewModel.ShowCompleted
        };
        showCompletedBox.Checked += (_, _) => ViewModel.ShowCompleted = true;
        showCompletedBox.Unchecked += (_, _) => ViewModel.ShowCompleted = false;
        panel.Children.Add(showCompletedBox);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Settings & Account",
            Content = panel,
            PrimaryButtonText = "Sync now",
            SecondaryButtonText = "Sign out",
            CloseButtonText = "Done",
            DefaultButton = ContentDialogButton.Close
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            await RunAsync(ViewModel.RefreshConnectionAsync);
        }
        else if (result == ContentDialogResult.Secondary)
        {
            await ConfirmSignOutAsync();
        }
    }

    private async Task ConfirmSignOutAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Sign out?",
            Content = "This removes the remembered password, encrypted session, and local cache. " +
                "Queued edits and conflicts must be resolved first.",
            PrimaryButtonText = "Sign out",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await RunAsync(ViewModel.SignOutAsync);
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
            _ = CaptureSnapshotAsync();
        }
        catch (Exception error)
        {
            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Reminders",
                Content = error.Message,
                CloseButtonText = "OK"
            }.ShowAsync();
        }
    }

    private async Task CaptureSnapshotAsync()
    {
        try
        {
            var snapshotDir = Environment.GetEnvironmentVariable("REMINDERS_SNAPSHOT_DIR");
            if (string.IsNullOrWhiteSpace(snapshotDir) || !Directory.Exists(snapshotDir))
            {
                return;
            }
            await Task.Delay(180);
            if (XamlRoot?.Content is not UIElement rootElement)
            {
                return;
            }
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(rootElement);
            var pixelBuffer = await bitmap.GetPixelsAsync();
            if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            {
                return;
            }
            var outputPath = Path.Combine(snapshotDir, "live-mock1-current.png");
            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            var encoder = await BitmapEncoder.CreateAsync(
                BitmapEncoder.PngEncoderId,
                stream.AsRandomAccessStream());
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth,
                (uint)bitmap.PixelHeight,
                192,
                192,
                pixelBuffer.ToArray());
            await encoder.FlushAsync();
        }
        catch
        {
        }
    }

    public void OpenReminder(string reminderId)
    {
        var item = ViewModel.Reminders.FirstOrDefault(
            candidate => candidate.Id.Equals(reminderId, StringComparison.Ordinal));
        if (item is not null)
        {
            ViewModel.SelectReminder(item);
        }
        else
        {
            _ = RunAsync(() => Task.FromException(
                new InvalidOperationException(
                    "The reminder no longer exists in the cached list.")));
        }
    }
}
