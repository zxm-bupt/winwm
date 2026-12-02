using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using WinWM.App.Platform;
using WinWM.Core;

namespace WinWM.App;

/// <summary>Version and environment shown in the UI and written to the log.</summary>
internal static class AppInfo
{
    /// <summary>e.g. "0.2.13" (from &lt;Version&gt; in the project file).</summary>
    public static string Version { get; } = FormatVersion(typeof(AppInfo).Assembly.GetName().Version);

    public static string Details() =>
        $"winwm {Version}\n" +
        $"Windows {Environment.OSVersion.Version}\n" +
        $"管理员身份：{(SystemChecks.IsElevated() ? "是" : "否")}\n" +
        $"程序位置：{AppPaths.ExePath}";

    private static string FormatVersion(System.Version? v) =>
        v is null ? "?" : v.Revision > 0 ? v.ToString(4) : v.ToString(3);
}

internal static class AppPaths
{
    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "winwm");
    public static string LogDir => Path.Combine(DataDir, "logs");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string TransitionsFile => Path.Combine(DataDir, "snap-transitions.json");
    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "winwm.exe");
}

/// <summary>Minimal thread-safe file logger: %LocalAppData%\winwm\logs\winwm-yyyyMMdd.log.</summary>
internal static class Log
{
    private static readonly object Gate = new();
    public static bool DebugEnabled { get; set; }

    public static void Debug(string msg) { if (DebugEnabled) Write("DBG", msg); }
    public static void Info(string msg) => Write("INF", msg);
    public static void Warn(string msg) => Write("WRN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERR", ex is null ? msg : $"{msg}: {ex}");

    private static void Write(string level, string msg)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} {level} {msg}";
        System.Diagnostics.Debug.WriteLine(line);
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogDir);
                File.AppendAllText(Path.Combine(AppPaths.LogDir, $"winwm-{DateTime.Now:yyyyMMdd}.log"),
                    line + Environment.NewLine);
            }
            catch (Exception)
            {
                // Logging must never take the app down (it also runs inside native callbacks).
            }
        }
    }
}

/// <summary>User settings stored as JSON.</summary>
internal sealed record Settings
{
    public List<string> ExcludedProcesses { get; init; } = [];
    public bool VerboseLog { get; init; }
    public bool ShowTaskbarIndicator { get; init; } = true;
    public bool EmbedIndicator { get; init; } = true;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.SettingsFile), Json) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            Log.Warn($"settings unreadable, using defaults: {ex.Message}");
        }
        return new Settings();
    }

    public void Save()
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, Json));
    }

    public IReadOnlySet<string> ExcludedSet() =>
        new HashSet<string>((ExcludedProcesses ?? []).OfType<string>().Select(NormalizeExe).Where(s => s.Length > 0),
            StringComparer.OrdinalIgnoreCase);

    public static string NormalizeExe(string name)
    {
        string n = name.Trim();
        return n.Length == 0 || n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n : n + ".exe";
    }
}

/// <summary>Persists the Win+Arrow transitions observed on this machine.</summary>
internal static class TransitionStore
{
    /// <summary>Bump when the way keys are sent changes: older measurements are then invalid.</summary>
    private const int FormatVersion = 2;

    private sealed record StoredTable(int Version, Dictionary<string, string> Transitions);

    public static TransitionTable Load()
    {
        var table = new TransitionTable();
        try
        {
            if (!File.Exists(AppPaths.TransitionsFile))
                return table;
            StoredTable? stored = null;
            try
            {
                stored = JsonSerializer.Deserialize<StoredTable>(File.ReadAllText(AppPaths.TransitionsFile));
            }
            catch (JsonException)
            {
                // 0.1 format (flat object): recorded with the broken key injection.
            }
            if (stored?.Version == FormatVersion && stored.Transitions is not null)
                table.Import(stored.Transitions);
            else
                Log.Info("snap transitions: discarding measurements from an older version");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"snap transitions unreadable, using defaults: {ex.Message}");
        }
        return table;
    }

    public static void Save(TransitionTable table)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(AppPaths.TransitionsFile, JsonSerializer.Serialize(
                new StoredTable(FormatVersion, table.Export()), new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"could not save snap transitions: {ex.Message}");
        }
    }

    public static void Reset()
    {
        try
        {
            File.Delete(AppPaths.TransitionsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"could not delete snap transitions: {ex.Message}");
        }
    }
}

/// <summary>Read-only checks of the Windows Snap settings this tool depends on.</summary>
internal static class SystemChecks
{
    /// <summary>Settings → System → Multitasking → "Snap windows".</summary>
    public static bool SnapEnabled() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WindowArrangementActive", "1") is not string v || v != "0";

    /// <summary>"When I snap a window, suggest what I can snap next to it" (Snap Assist). Default is on.</summary>
    public static bool SnapAssistEnabled() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
            "SnapAssist", 1) is not int v || v != 0;

    public static bool IsElevated() => Elevation.IsProcessElevated((uint)Environment.ProcessId) == true;

    public static List<string> Problems()
    {
        var list = new List<string>();
        if (!SnapEnabled())
            list.Add("Windows 的“贴靠窗口”已关闭，将改用 SetWindowPos 摆放窗口。");
        if (SnapAssistEnabled())
            list.Add("“贴靠窗口时建议可贴靠的其他窗口”（贴靠辅助）仍开启，会打断自动布局。请在 设置 → 系统 → 多任务处理 → 贴靠窗口 中关闭。");
        return list;
    }
}

/// <summary>Start with Windows. Elevated: scheduled task with highest privileges; otherwise HKCU Run.</summary>
internal static class Autostart
{
    private const string TaskName = "winwm";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(TaskName) is string || RunSchtasks("/Query", "/TN", TaskName) == 0;
    }

    public static void Set(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
        key.DeleteValue(TaskName, throwOnMissingValue: false);
        if (SystemChecks.IsElevated())
            RunSchtasks("/Delete", "/TN", TaskName, "/F");
        if (!enabled)
            return;

        if (SystemChecks.IsElevated()
            && RunSchtasks("/Create", "/TN", TaskName, "/TR", $"\"{AppPaths.ExePath}\"", "/SC", "ONLOGON", "/RL", "HIGHEST", "/F") == 0)
        {
            Log.Info("autostart: scheduled task (highest privileges)");
            return;
        }
        key.SetValue(TaskName, $"\"{AppPaths.ExePath}\"");
        Log.Info("autostart: HKCU Run");
    }

    private static int RunSchtasks(params string[] args)
    {
        var psi = new ProcessStartInfo("schtasks.exe") { CreateNoWindow = true, UseShellExecute = false };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        try
        {
            using Process? p = Process.Start(psi);
            if (p is null)
                return -1;
            p.WaitForExit(5000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Warn($"schtasks failed: {ex.Message}");
            return -1;
        }
    }
}
