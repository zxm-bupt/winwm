using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WinWM.App.Platform;
using WinWM.Core;

namespace WinWM.App;

/// <summary>
/// Small strip over the left end of the taskbar: one pill per virtual desktop showing its window
/// count; the current desktop is highlighted with the accent color, and clicking a pill switches to
/// that desktop. Windows 11 has no API to host content inside the taskbar, so this is a topmost,
/// non-activating overlay that follows the taskbar (position, light/dark theme, auto-hide) and
/// hides while a full-screen app is in front.
/// </summary>
/// <remarks>
/// Not embedded with SetParent into Shell_TrayWnd: a cross-process child attaches this UI thread's
/// input queue to Explorer's (breaking the tray context menu) and WPF layered windows do not render
/// as children (tried in 0.3.4).
/// </remarks>
internal sealed class TaskbarIndicator : Window
{
    private const double MarginDip = 12;
    private readonly Engine _engine;
    private readonly StackPanel _pills = new() { Orientation = Orientation.Horizontal };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private DesktopSnapshot? _snapshot;
    private bool _lightTaskbar;
    private nint _hwnd;
    private string? _hiddenReason = "starting";
    private string? _coveredBy;


    public TaskbarIndicator(Engine engine)
    {
        _engine = engine;
        ThemeMode = ThemeMode.None; // custom look; no Fluent window chrome or backdrop
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = "winwm indicator";
        Content = _pills;
        Opacity = 0; // shown once positioned over the taskbar
        _lightTaskbar = TaskbarIsLight();
        SourceInitialized += OnSourceInitialized;
        _timer.Tick += (_, _) => Refresh();
    }

    public void Update(DesktopSnapshot snapshot)
    {
        _snapshot = snapshot;
        Render();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        // Tool window: not in Alt+Tab; no-activate: clicking it never steals focus.
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE,
            (nint)(ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE));
        _engine.PinWindow(_hwnd); // stay visible on every virtual desktop
        _timer.Start();
        Render();
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }

    private void Render()
    {
        if (_snapshot is not { } s || _hwnd == 0)
            return;
        Brush text = _lightTaskbar ? new SolidColorBrush(Color.FromArgb(0xE4, 0, 0, 0)) : Brushes.White;
        Brush idle = new SolidColorBrush(_lightTaskbar ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        Brush accent = new SolidColorBrush(AccentColor());

        _pills.Children.Clear();
        for (int i = 0; i < s.WindowCounts.Count; i++)
        {
            int index = i, count = s.WindowCounts[i];
            bool current = i == s.Current;
            var pill = new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = current ? accent : idle,
                MinWidth = 24,
                Height = 22,
                Margin = new Thickness(2, 0, 2, 0),
                Padding = new Thickness(6, 0, 6, 0),
                Cursor = Cursors.Hand,
                ToolTip = current ? $"当前桌面，{count} 个窗口" : $"{count} 个窗口，点击切换",
                Child = new TextBlock
                {
                    Text = count.ToString(),
                    FontSize = 12,
                    FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = current ? Brushes.White : text,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            pill.MouseLeftButtonUp += (_, _) => _engine.SwitchDesktop(index);
            _pills.Children.Add(pill);
        }
        _pills.Opacity = s.Paused ? 0.45 : 1;
        UpdateLayout();
        Reposition();
    }

    private void Refresh()
    {
        bool light = TaskbarIsLight();
        if (light != _lightTaskbar)
        {
            _lightTaskbar = light;
            Render(); // also repositions
        }
        else
        {
            Reposition();
        }
    }

    /// <summary>Places the strip at the left end of the taskbar, or hides it (fully transparent = click-through).</summary>
    private void Reposition()
    {
        if (_hwnd == 0)
            return;
        int sh = Native.GetSystemMetrics(Native.SM_CYSCREEN);
        // The docked taskbar band as the shell reports it. The Shell_TrayWnd window rect is not
        // reliable: Windows 11 enlarges that window while taskbar flyouts and menus are open.
        var abd = new Native.APPBARDATA { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.APPBARDATA>() };
        bool found = Native.SHAppBarMessage(Native.ABM_GETTASKBARPOS, ref abd) != 0;
        Native.RECT tb = abd.rc;
        int tbW = tb.Right - tb.Left, tbH = tb.Bottom - tb.Top;
        int visibleH = Math.Min(tb.Bottom, sh) - Math.Max(tb.Top, 0);
        string? hidden = !found ? "taskbar not found"
            : _snapshot is null ? "no data yet"
            : tbW <= tbH ? "vertical taskbar"
            : AutoHiddenNow(tbH) ? "taskbar auto-hidden"
            : FullScreenAppActive() ? "full-screen app"
            : null;
        if (hidden != _hiddenReason)
        {
            Log.Info((hidden is null ? "indicator shown" : $"indicator hidden: {hidden}") +
                      $" (taskbar {tb.Left},{tb.Top},{tb.Right},{tb.Bottom}, visible={Native.IsWindowVisible(_hwnd)})");
            _hiddenReason = hidden;
        }
        Opacity = hidden is null ? 1 : 0;
        if (hidden is not null)
            return;

        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        int h = (int)Math.Ceiling(ActualHeight * scale);
        int x = tb.Left + (int)(MarginDip * scale);
        int y = Math.Max(tb.Top, 0) + (Math.Max(visibleH, h) - h) / 2;
        // Every tick: re-show (in case the shell hid us) and re-assert topmost above the taskbar.
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        CheckCovered(x, y, h);
    }

    /// <summary>
    /// Detects another window drawn over the strip (e.g. the taskbar after a shell flyout). If so,
    /// leaves and re-enters the topmost band, which puts us back at its top; logs what covered us.
    /// </summary>
    private void CheckCovered(int x, int y, int h)
    {
        var pt = new Native.POINT { X = x + 4, Y = y + h / 2 };
        nint hit = Native.WindowFromPoint(pt);
        nint root = hit != 0 ? Native.GetAncestor(hit, Native.GA_ROOT) : 0;
        string? cover = root == 0 || root == _hwnd ? null : Describe(root);
        if (cover != _coveredBy)
        {
            Log.Info(cover is null ? "indicator on top again" : $"indicator covered by {cover}");
            _coveredBy = cover;
        }
        if (cover is null)
            return;
        Native.SetWindowPos(_hwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    private static string Describe(nint hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        return $"{SnapDriver.Hex(hwnd)} [{WindowFilter.ProcessName(pid) ?? "?"}|{WindowFilter.ClassName(hwnd)}]";
    }

    /// <summary>Only when auto-hide is actually enabled: is the taskbar currently slid off-screen?</summary>
    private static bool AutoHiddenNow(int bandHeight)
    {
        var abd = new Native.APPBARDATA { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.APPBARDATA>() };
        if (((int)Native.SHAppBarMessage(Native.ABM_GETSTATE, ref abd) & Native.ABS_AUTOHIDE) == 0)
            return false;
        nint taskbar = Native.FindWindow("Shell_TrayWnd", null);
        if (taskbar == 0 || !Native.GetWindowRect(taskbar, out Native.RECT r))
            return false;
        int sh = Native.GetSystemMetrics(Native.SM_CYSCREEN);
        // Slid away: less than half of the band height is on screen at the bottom edge.
        return sh - r.Top < bandHeight / 2;
    }

    /// <summary>
    /// Asks the shell instead of comparing window sizes: the Start menu, search and other shell
    /// surfaces cover the whole screen while open but are not full-screen apps.
    /// </summary>
    private static bool FullScreenAppActive()
    {
        if (Native.SHQueryUserNotificationState(out int state) != 0)
            return false;
        if (state is Native.QUNS_RUNNING_D3D_FULL_SCREEN or Native.QUNS_PRESENTATION_MODE)
            return true;
        if (state != Native.QUNS_BUSY)
            return false;
        // "Busy" is also reported while a full-screen shell surface (Quick Settings, notification
        // center, Start, search) is in front, and can stick after it closes because focus stays on
        // its invisible host window. Only a real, visible app window counts.
        nint fg = Native.GetForegroundWindow();
        if (fg == 0 || !Native.IsWindowVisible(fg))
            return false;
        if (Native.DwmGetWindowAttribute(fg, Native.DWMWA_CLOAKED, out int cloak, sizeof(int)) == 0 && cloak != 0)
            return false;
        if (ShellClasses.Contains(WindowFilter.ClassName(fg)))
            return false;
        Native.GetWindowThreadProcessId(fg, out uint pid);
        return WindowFilter.ProcessName(pid) is not string exe || !ShellProcesses.Contains(exe);
    }

    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "Windows.UI.Core.CoreWindow",
        "ControlCenterWindow", "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
        "NotifyIconOverflowWindow", "Shell_InputSwitchTopLevelWindow",
    };

    private static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "SearchHost.exe",
        "ShellHost.exe", "TextInputHost.exe", "LockApp.exe",
    };

    internal static bool TaskbarIsLight() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 0) is int v && v != 0;

    internal static Color AccentColor()
    {
        if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null) is int abgr)
        {
            uint u = unchecked((uint)abgr);
            return Color.FromRgb((byte)u, (byte)(u >> 8), (byte)(u >> 16));
        }
        return Color.FromRgb(0x00, 0x78, 0xD4);
    }
}
