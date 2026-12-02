using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using H.NotifyIcon.Core;
using WinWM.App.Platform;

namespace WinWM.App;

public partial class SettingsWindow : Window
{
    private readonly App _app;

    internal SettingsWindow(App app)
    {
        _app = app;
        InitializeComponent();
        VersionText.Text = $"版本 {AppInfo.Version}";
        Title = $"winwm 设置 - {AppInfo.Version}";
        ExcludedBox.Text = string.Join(Environment.NewLine, app.CurrentSettings.ExcludedProcesses);
        AutostartBox.IsChecked = Autostart.IsEnabled();
        VerboseBox.IsChecked = app.CurrentSettings.VerboseLog;
        IndicatorBox.IsChecked = app.CurrentSettings.ShowTaskbarIndicator;
        EmbedBox.IsChecked = app.CurrentSettings.EmbedIndicator;
        RefreshStatus();
    }

    internal void RefreshStatus()
    {
        StatusPanel.Children.Clear();
        bool paused = _app.Engine?.Paused ?? true;
        AddStatus(!paused, paused ? "平铺已暂停" : "自动平铺运行中");
        AddStatus(SystemChecks.SnapEnabled(), "Windows 贴靠窗口已开启",
            "设置 → 系统 → 多任务处理 → 贴靠窗口");
        AddStatus(!SystemChecks.SnapAssistEnabled(), "贴靠辅助已关闭",
            "请关闭“贴靠窗口时建议可贴靠的其他窗口”，否则会打断自动布局");
        AddStatus(SystemChecks.IsElevated(), "以管理员身份运行",
            "未以管理员身份运行时，管理员窗口不会被平铺");
    }

    private void AddStatus(bool ok, string text, string? hint = null)
    {
        var row = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        row.Children.Add(new TextBlock { Text = (ok ? "✓  " : "⚠  ") + text, FontWeight = ok ? FontWeights.Normal : FontWeights.SemiBold });
        if (!ok && hint is not null)
            row.Children.Add(new TextBlock { Text = hint, Opacity = 0.7, Margin = new Thickness(22, 0, 0, 0), TextWrapping = TextWrapping.Wrap });
        StatusPanel.Children.Add(row);
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var settings = _app.CurrentSettings with
        {
            ExcludedProcesses = ExcludedBox.Text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Settings.NormalizeExe).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            VerboseLog = VerboseBox.IsChecked == true,
            ShowTaskbarIndicator = IndicatorBox.IsChecked == true,
            EmbedIndicator = EmbedBox.IsChecked == true,
        };
        try
        {
            Autostart.Set(AutostartBox.IsChecked == true);
            _app.ApplySettings(settings);
            _app.Notify("winwm", "设置已保存。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("saving settings failed", ex);
            MessageBox.Show(this, $"保存失败：{ex.Message}", "winwm", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnOpenLogs(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.LogDir);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { AppPaths.LogDir } });
    }

    /// <summary>Opens a test window and lets the engine snap it through every slot transition.</summary>
    private void OnSelfTest(object sender, RoutedEventArgs e)
    {
        Engine? engine = _app.Engine;
        if (engine is null)
            return;
        SelfTestButton.IsEnabled = false;
        var target = new Window
        {
            Title = "winwm Snap 自检窗口（请勿操作）",
            Width = 640,
            Height = 420,
            Content = new TextBlock
            {
                Text = "正在测试原生 Snap…\n请不要操作键盘和鼠标。",
                FontSize = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            },
        };
        target.Show();
        nint hwnd = new WindowInteropHelper(target).Handle;

        SnapSelfTest.Result? result = null;
        engine.RunExclusive(
            snap => result = SnapSelfTest.Run(snap, hwnd,
                msg => Dispatcher.BeginInvoke(() => SelfTestText.Text = msg)),
            () => Dispatcher.BeginInvoke(() =>
            {
                target.Close();
                SelfTestButton.IsEnabled = true;
                if (result is null)
                {
                    SelfTestText.Text = "自检失败，详情见日志。";
                    return;
                }
                Log.Info("snap self-test report:\n" + result.Report);
                SelfTestText.Text =
                    $"已测量 {result.Measured} 种按键组合（其中 {result.DifferedFromGuess} 种与默认假设不同，已按实测更新）。\n" +
                    $"{result.NativePairs}/{result.Pairs} 种槽位切换可用原生 Snap，其余直接摆放。完整报告已写入日志。";
                _app.Notify("Snap 自检完成", SelfTestText.Text,
                    result.Unreachable == 0 ? NotificationIcon.Info : NotificationIcon.Warning);
            }));
    }
}
