using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace Reminders_App;

internal sealed class TrayIcon : IDisposable
{
    private const int NifMessage = 0x01;
    private const int NifIcon = 0x02;
    private const int NifTip = 0x04;
    private const int NimAdd = 0;
    private const int NimDelete = 2;
    private const uint CallbackMessage = 0x8000;
    private const uint WmCommand = 0x0111;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;
    private const int ReopenCommand = 1001;
    private const int ExitCommand = 1002;
    private const int ShowWindowDefault = 9;
    private const uint ImageIcon = 1;
    private const uint LoadFromFile = 0x0010;
    private const uint LoadDefaultSize = 0x0040;
    private readonly nint _window;
    private readonly Action _reopen;
    private readonly Action _exit;
    private readonly WndProc _newWindowProc;
    private nint _previousWindowProc;
    private bool _added;

    public TrayIcon(Window window, Action reopen, Action exit)
    {
        _window = WindowNative.GetWindowHandle(window);
        _reopen = reopen;
        _exit = exit;
        _newWindowProc = WindowProc;
        _previousWindowProc = SetWindowLongPtr(_window, -4, Marshal.GetFunctionPointerForDelegate(_newWindowProc));
        var data = new NotifyIconData
        {
            Size = Marshal.SizeOf<NotifyIconData>(),
            Window = _window,
            Id = 1,
            Flags = NifMessage | NifIcon | NifTip,
            Callback = CallbackMessage,
            Icon = LoadImage(
                0,
                Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"),
                ImageIcon,
                0,
                0,
                LoadFromFile | LoadDefaultSize),
            Tip = "iCloud Reminders Windows"
        };
        if (!ShellNotifyIcon(NimAdd, ref data))
        {
            RestoreWindowProcedure();
            throw new InvalidOperationException("Windows rejected the tray icon registration.");
        }
        _added = true;
    }

    private nint WindowProc(nint window, uint message, nint wParam, nint lParam)
    {
        if (message == CallbackMessage)
        {
            var notification = (uint)lParam & 0xffff;
            if (notification == WmLButtonUp)
            {
                _reopen();
            }
            else if (notification == WmRButtonUp)
            {
                ShowContextMenu();
            }
            return 0;
        }
        if (message == WmCommand)
        {
            switch ((uint)wParam & 0xffff)
            {
                case ReopenCommand:
                    _reopen();
                    return 0;
                case ExitCommand:
                    _exit();
                    return 0;
            }
        }
        return CallWindowProc(_previousWindowProc, window, message, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenu(menu, MfString, ReopenCommand, "Open iCloud Reminders");
        AppendMenu(menu, MfSeparator, 0, "");
        AppendMenu(menu, MfString, ExitCommand, "Exit");
        GetCursorPos(out var point);
        SetForegroundWindow(_window);
        var command = TrackPopupMenu(
            menu, TpmRightButton | TpmReturnCmd, point.X, point.Y, 0, _window, 0);
        DestroyMenu(menu);
        if (command == ReopenCommand)
        {
            _reopen();
        }
        else if (command == ExitCommand)
        {
            _exit();
        }
    }

    public void RestoreWindow()
    {
        ShowWindow(_window, ShowWindowDefault);
        SetForegroundWindow(_window);
    }

    public void HideWindow() => ShowWindow(_window, 0);

    public void Dispose()
    {
        if (_added)
        {
            var data = new NotifyIconData
            {
                Size = Marshal.SizeOf<NotifyIconData>(),
                Window = _window,
                Id = 1
            };
            ShellNotifyIcon(NimDelete, ref data);
            _added = false;
        }
        RestoreWindowProcedure();
        GC.SuppressFinalize(this);
    }

    private void RestoreWindowProcedure()
    {
        if (_previousWindowProc != 0)
        {
            SetWindowLongPtr(_window, -4, _previousWindowProc);
            _previousWindowProc = 0;
        }
    }

    private delegate nint WndProc(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", CharSet = CharSet.Unicode)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    [DllImport("user32.dll")]
    private static extern nint CallWindowProc(
        nint previous, nint window, uint message, nint wParam, nint lParam);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(int message, ref NotifyIconData data);

    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)]
    private static extern nint LoadImage(
        nint instance,
        string name,
        uint type,
        int width,
        int height,
        uint load);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(nint menu, uint flags, uint id, string text);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(
        nint menu, uint flags, int x, int y, int reserved, nint window, nint rectangle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint menu);
}
