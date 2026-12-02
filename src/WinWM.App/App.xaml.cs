using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using WinWM.App.Platform;
using WinWM.Core;

namespace WinWM.App;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private Engine? _engine;
    private TaskbarIcon? _tray;
    private MenuItem? _pauseItem;
    private SettingsWindow? _settingsWindow;
    private TaskbarIndicator? _indicator;
    private EmbeddedIndicator? _embedded;
    private bool _embedFailed; // this session: embedding did not work, use the overlay
    private DesktopSnapshot? _lastSnapshot;

    internal Settings CurrentSettings { get; private set; } = new();
    internal Engine? Engine => _engine;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("unhandled exception (process terminating)", args.ExceptionObject as Exception);

        bool created;
        try
        {
            _singleInstance = new Mutex(true, @"Local\winwm.single-instance", out created);
        }
        catch (UnauthorizedAccessException)
        {
            created = false; // owned by an elevated instance
        }
        if (!created)
        {
            MessageBox.Show("winwm 已在运行（见任务栏通知区域）。", "winwm", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("unhandled UI exception", args.Exception);
            args.Handled = true;
        };

        CurrentSettings = Settings.Load();
        Log.DebugEnabled = CurrentSettings.VerboseLog;
        Log.Info($"winwm {AppInfo.Version} starting; Windows {Environment.OSVersion.Version}; elevated={SystemChecks.IsElevated()}");

        CreateTray();
        _engine = new Engine(() => CurrentSettings.ExcludedSet());
        _engine.PausedChanged += paused => Dispatcher.BeginInvoke(() => UpdatePauseItem(paused));
        _engine.SnapshotChanged += snapshot => Dispatcher.BeginInvoke(() =>
        {
            _lastSnapshot = snapshot;
            _indicator?.Update(snapshot);
            _embedded?.Update(snapshot);
        });
        _engine.Error += msg => Dispatcher.BeginInvoke(() =>
            Notify("平铺已暂停", $"发生错误：{msg}\n从托盘菜单选择“继续平铺”可重新平铺。", NotificationIcon.Error));
        try
        {
            await _engine.StartAsync();
        }
        catch (Exception ex)
        {
            Log.Error("startup failed", ex);
            MessageBox.Show($"winwm 启动失败：\n\n{ex.Message}", "winwm", MessageBoxButton.OK, MessageBoxImage.Error);
            ExitApp();
            return;
        }

        ApplyIndicatorSetting();
        List<string> problems = SystemChecks.Problems();
        foreach (string p in problems)
            Log.Warn(p);
        Notify("winwm 已启动", problems.Count > 0 ? string.Join("\n", problems) : "自动平铺已开启。",
            problems.Count > 0 ? NotificationIcon.Warning : NotificationIcon.Info);
    }

    private void CreateTray()
    {
        _pauseItem = new MenuItem { Header = "暂停平铺" };
        _pauseItem.Click += (_, _) => _engine?.SetPaused(!_engine.Paused);
        var retile = new MenuItem { Header = "重新平铺" };
        retile.Click += (_, _) => _engine?.Retile();
        var diagnose = new MenuItem { Header = "诊断当前窗口（3 秒后）" };
        diagnose.Click += (_, _) => DiagnoseAfterDelay();
        var settings = new MenuItem { Header = "设置…" };
        settings.Click += (_, _) => ShowSettings();
        var exit = new MenuItem { Header = "退出" };
        exit.Click += (_, _) => ExitApp();

        var about = new MenuItem { Header = $"关于 winwm {AppInfo.Version}" };
        about.Click += (_, _) => ShowAbout();

        var menu = new ContextMenu();
        menu.Items.Add(about);
        menu.Items.Add(new Separator());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(retile);
        menu.Items.Add(diagnose);
        menu.Items.Add(new Separator());
        menu.Items.Add(settings);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);

        _tray = new TaskbarIcon
        {
            ToolTipText = TrayTip(paused: false),
            IconSource = new BitmapImage(new Uri("pack://application:,,,/Assets/winwm.ico")),
            ContextMenu = menu,
            NoLeftClickDelay = true,
        };
        _tray.TrayLeftMouseUp += (_, _) => ShowSettings();
        _tray.ForceCreate(enablesEfficiencyMode: false);
    }

    private void UpdatePauseItem(bool paused)
    {
        if (_pauseItem is not null)
            _pauseItem.Header = paused ? "继续平铺" : "暂停平铺";
        if (_tray is not null)
            _tray.ToolTipText = TrayTip(paused);
        _settingsWindow?.RefreshStatus();
    }

    private static string TrayTip(bool paused) => $"winwm {AppInfo.Version} - {(paused ? "已暂停" : "自动平铺")}";

    /// <summary>Shows the version; it is also copied to the clipboard for bug reports.</summary>
    private void ShowAbout()
    {
        string details = AppInfo.Details();
        try
        {
            Clipboard.SetText(details);
            details += "\n（已复制到剪贴板）";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Clipboard busy: showing the version is enough.
        }
        Notify("关于 winwm", details);
    }

    /// <summary>Gives the user 3 s to bring the problem window to the front, then diagnoses it.</summary>
    private async void DiagnoseAfterDelay()
    {
        Notify("诊断当前窗口", "请在 3 秒内切换到要诊断的窗口。");
        await Task.Delay(3000);
        _engine?.DiagnoseForeground(summary => Dispatcher.BeginInvoke(() => Notify("诊断结果", summary)));
    }

    internal void ShowSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(this);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        _settingsWindow.Activate();
    }

    private bool _exiting;

    private void ApplyIndicatorSetting()
    {
        bool show = CurrentSettings.ShowTaskbarIndicator && _engine is not null && !_exiting;
        bool embed = show && CurrentSettings.EmbedIndicator && !_embedFailed;
        if (embed)
        {
            CloseOverlay();
            if (_embedded is not null)
                return;
            _embedded = new EmbeddedIndicator(_engine!, reason => Dispatcher.BeginInvoke(() => OnEmbedFailed(reason)));
            if (_lastSnapshot is not null)
                _embedded.Update(_lastSnapshot);
            return;
        }
        StopEmbedded();
        if (show)
        {
            if (_indicator is not null)
                return;
            var indicator = new TaskbarIndicator(_engine!);
            indicator.Closed += (_, _) => OnIndicatorClosed(indicator);
            _indicator = indicator;
            indicator.Show();
            if (_lastSnapshot is not null)
                indicator.Update(_lastSnapshot);
        }
        else
        {
            CloseOverlay();
        }
    }

    private void CloseOverlay()
    {
        TaskbarIndicator? old = _indicator;
        _indicator = null;
        old?.Close();
    }

    private void StopEmbedded()
    {
        EmbeddedIndicator? old = _embedded;
        _embedded = null;
        old?.Dispose();
    }

    /// <summary>Embedding did not render: use the overlay for the rest of this session.</summary>
    private void OnEmbedFailed(string reason)
    {
        if (_embedded is null)
            return;
        _embedFailed = true;
        StopEmbedded();
        ApplyIndicatorSetting();
        Notify("任务栏指示器", $"无法嵌入任务栏，已改用悬浮显示。\n{reason}", NotificationIcon.Warning);
    }

    /// <summary>Recreates the indicator if it was closed unexpectedly.</summary>
    private void OnIndicatorClosed(TaskbarIndicator indicator)
    {
        if (_indicator != indicator)
            return; // closed on purpose
        _indicator = null;
        Log.Info("indicator was closed unexpectedly; recreating in 3 s");
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ApplyIndicatorSetting();
        };
        timer.Start();
    }

    internal void ApplySettings(Settings settings)
    {
        CurrentSettings = settings;
        Log.DebugEnabled = settings.VerboseLog;
        ApplyIndicatorSetting();
        settings.Save();
        _engine?.Retile();
    }

    internal void Notify(string title, string message, NotificationIcon icon = NotificationIcon.Info)
    {
        try
        {
            _tray?.ShowNotification(title, message, icon);
        }
        catch (InvalidOperationException ex)
        {
            Log.Warn($"notification failed: {ex.Message}");
        }
    }

    private void ExitApp()
    {
        _exiting = true;
        CloseOverlay();
        StopEmbedded();
        _engine?.Dispose();
        _tray?.Dispose();
        Log.Info("exit");
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
