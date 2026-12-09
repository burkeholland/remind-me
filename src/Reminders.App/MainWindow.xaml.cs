using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Foundation;
using Windows.UI;

namespace Reminders_App;

public sealed partial class MainWindow : Window
{
    private readonly TrayIcon _tray;
    private readonly InputNonClientPointerSource _nonClientPointerSource;
    private SizeInt32? _sizeBeforeCompactMode;
    private bool _compactWindowActive;
    private bool _exiting;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        _nonClientPointerSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        AppTitleBar.Loaded += (_, _) =>
        {
            if (AppTitleBar.XamlRoot is { } xamlRoot)
            {
                xamlRoot.Changed += (_, _) => UpdateTitleBarInputRegions();
            }
            UpdateTitleBarInputRegions();
        };
        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarInputRegions();
        AlwaysOnTopButton.SizeChanged += (_, _) => UpdateTitleBarInputRegions();
        ConfigureTitleBarButtons();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        var (startWidth, startHeight) = (1440, 960);
#if DEBUG
        // Lets visual tests launch at an exact size, e.g. REMINDERS_DEBUG_SIZE=800x600.
        if (Environment.GetEnvironmentVariable("REMINDERS_DEBUG_SIZE")?.Split('x') is [var w, var h]
            && int.TryParse(w, out var debugWidth) && int.TryParse(h, out var debugHeight))
        {
            (startWidth, startHeight) = (debugWidth, debugHeight);
        }
#endif
        ResizeToTargetDips(startWidth, startHeight);
        RootFrame.Navigate(typeof(MainPage));
        _tray = new TrayIcon(this, ShowFromTray, Exit);
        AppWindow.Closing += AppWindow_Closing;
        Closed += Window_Closed;
        if (RootFrame.Content is MainPage page)
        {
            page.Notifications.ReminderActivated += OpenReminder;
            UpdatePinVisual(page.ViewModel.AlwaysOnTop);
            UpdateSidebarToggle(page.ViewModel.CanUseApp, page.ViewModel.IsCompactMode);
            page.ViewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.CanUseApp))
                {
                    UpdateSidebarToggle(page.ViewModel.CanUseApp, page.ViewModel.IsCompactMode);
                    return;
                }
                if (args.PropertyName == nameof(MainViewModel.IsCompactMode))
                {
                    UpdateCompactWindow(page.ViewModel.IsCompactMode);
                    UpdateSidebarToggle(page.ViewModel.CanUseApp, page.ViewModel.IsCompactMode);
                    return;
                }
                if (args.PropertyName == nameof(MainViewModel.AlwaysOnTop))
                {
                    UpdatePinVisual(page.ViewModel.AlwaysOnTop);
                    if (AppWindow.Presenter is OverlappedPresenter presenter)
                    {
                        presenter.IsAlwaysOnTop = page.ViewModel.AlwaysOnTop;
                    }
                }
            };
        }
    }

    private void UpdateTitleBarInputRegions()
    {
        if (AlwaysOnTopButton.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var captionWidth = AppWindow.TitleBar.RightInset / xamlRoot.RasterizationScale;
        if (captionWidth > 0)
        {
            AlwaysOnTopButton.Width = Math.Round(captionWidth / 3);
            AlwaysOnTopButton.Margin = new Thickness(0, 0, captionWidth, 0);
        }

        var scale = xamlRoot.RasterizationScale;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            var compact = RootFrame.Content is MainPage page && page.ViewModel.IsCompactMode;
            presenter.PreferredMinimumWidth = (int)Math.Ceiling((compact ? 320 : 400) * scale);
            presenter.PreferredMinimumHeight = (int)Math.Ceiling((compact ? 400 : 560) * scale);
        }
        _nonClientPointerSource.SetRegionRects(
            NonClientRegionKind.Passthrough,
            [ToScreenRect(AlwaysOnTopButton, scale), ToScreenRect(SidebarToggleButton, scale)]);
    }

    private static RectInt32 ToScreenRect(FrameworkElement element, double scale)
    {
        var bounds = element.TransformToVisual(null).TransformBounds(
            new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        return new RectInt32(
            (int)Math.Round(bounds.X * scale),
            (int)Math.Round(bounds.Y * scale),
            (int)Math.Round(bounds.Width * scale),
            (int)Math.Round(bounds.Height * scale));
    }

    private void SidebarToggle_Click(object sender, RoutedEventArgs e)
    {
        if (RootFrame.Content is MainPage page)
        {
            page.ToggleSidebar();
        }
    }

    private async void AlwaysOnTop_Click(object sender, RoutedEventArgs e)
    {
        if (RootFrame.Content is MainPage page)
        {
            await page.SetAlwaysOnTopAsync(!page.ViewModel.AlwaysOnTop);
        }
    }

    private void UpdateSidebarToggle(bool visible, bool compact)
    {
        // The sign-in screen has no sidebar, so a hamburger there would do nothing.
        SidebarToggleButton.Visibility = visible && !compact ? Visibility.Visible : Visibility.Collapsed;
        UpdateTitleBarInputRegions();
    }

    private void UpdateCompactWindow(bool compact)
    {
        if (_compactWindowActive == compact)
        {
            return;
        }

        if (compact)
        {
            _sizeBeforeCompactMode = AppWindow.Size;
            _compactWindowActive = true;
            UpdateTitleBarInputRegions();
            ResizeToDips(340, 460);
        }
        else
        {
            _compactWindowActive = false;
            UpdateTitleBarInputRegions();
            if (_sizeBeforeCompactMode is { } size)
            {
                AppWindow.Resize(size);
            }
            _sizeBeforeCompactMode = null;
        }
    }

    private void UpdatePinVisual(bool pinned)
    {
        AlwaysOnTopIcon.Glyph = pinned ? "\uE840" : "\uE718";
        if (pinned)
        {
            AlwaysOnTopIcon.Foreground = new SolidColorBrush(Color.FromArgb(255, 37, 99, 235));
        }
        else
        {
            AlwaysOnTopIcon.ClearValue(IconElement.ForegroundProperty);
        }
        var label = pinned ? "Unpin from top" : "Keep on top";
        ToolTipService.SetToolTip(AlwaysOnTopButton, label);
        AutomationProperties.SetName(AlwaysOnTopButton, label);
    }

    private void ConfigureTitleBarButtons()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }
        var titleBar = AppWindow.TitleBar;
        titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = Color.FromArgb(255, 125, 135, 154);
        titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 145, 155, 173);
        titleBar.ButtonHoverBackgroundColor = Color.FromArgb(24, 23, 32, 51);
        titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 23, 32, 51);
        titleBar.ButtonPressedBackgroundColor = Color.FromArgb(40, 23, 32, 51);
        titleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 23, 32, 51);
    }

    private void ResizeToTargetDips(int widthDips, int heightDips)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96u;
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var targetWidth = (int)Math.Round(widthDips * scale);
        var targetHeight = (int)Math.Round(heightDips * scale);

        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (displayArea is not null)
        {
            var workArea = displayArea.WorkArea;
            var width = Math.Min(targetWidth, Math.Max(800, workArea.Width - 48));
            var height = Math.Min(targetHeight, Math.Max(600, workArea.Height - 48));
            var x = workArea.X + Math.Max(0, (workArea.Width - width) / 2);
            var y = workArea.Y + Math.Max(0, (workArea.Height - height) / 2);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }
        else
        {
            AppWindow.Resize(new SizeInt32(targetWidth, targetHeight));
        }
        AppWindow.MoveInZOrderAtTop();
    }

    private void ResizeToDips(int widthDips, int heightDips)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96u;
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        AppWindow.Resize(new SizeInt32(
            (int)Math.Round(widthDips * scale),
            (int)Math.Round(heightDips * scale)));
    }

    public void OpenReminder(string reminderId)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            BringToFront();
            (RootFrame.Content as MainPage)?.OpenReminder(reminderId);
        });
    }

    public void BringToFront()
    {
        _tray.RestoreWindow();
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Restore();
        }
        AppWindow.MoveInZOrderAtTop();
        Activate();
    }

    private void AppWindow_Closing(
        AppWindow sender,
        AppWindowClosingEventArgs args)
    {
        if (_exiting)
        {
            return;
        }
        args.Cancel = true;
        _tray.HideWindow();
    }

    private void ShowFromTray()
    {
        _tray.RestoreWindow();
        Activate();
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Exit();

    private void Exit()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        Close();
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        _tray.Dispose();
        (RootFrame.Content as MainPage)?.Notifications.Dispose();
        Application.Current.Exit();
    }
}
