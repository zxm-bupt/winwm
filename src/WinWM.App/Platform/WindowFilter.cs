using System.IO;

namespace WinWM.App.Platform;

/// <summary>Decides which top-level windows participate in tiling.</summary>
internal sealed class WindowFilter(VirtualDesktops vda, Func<IReadOnlySet<string>> excludedProcesses)
{
    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "MultitaskingViewFrame", "ForegroundStaging", "XamlExplorerHostIslandWindow",
        "TopLevelWindowForOverflowXamlIsland", "#32770", "ConsoleWindowClass_Hidden",
    };

    private static readonly HashSet<string> ExcludedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "SearchHost.exe", "SearchApp.exe",
        "LockApp.exe", "TextInputHost.exe", "ShellHost.exe",
    };

    private const int DWM_CLOAKED_SHELL = 2;
    private readonly uint _ownPid = Native.GetCurrentProcessId();
    private readonly bool _selfElevated = Elevation.IsProcessElevated(Native.GetCurrentProcessId()) == true;

    /// <summary>
    /// Cheap check usable inside the WinEvent callback: unowned top-level window.
    /// </summary>
    public static bool IsRootUnowned(nint hwnd) =>
        Native.GetAncestor(hwnd, Native.GA_ROOT) == hwnd && Native.GetWindow(hwnd, Native.GW_OWNER) == 0;

    /// <param name="allowOtherDesktop">
    /// Also accept windows cloaked only because they live on another virtual desktop (startup scan).
    /// </param>
    public bool IsTileable(nint hwnd, bool allowOtherDesktop = false) => RejectReason(hwnd, allowOtherDesktop) is null;

    /// <summary>Null if the window is tiled; otherwise the rule that excludes it (for logs and diagnostics).</summary>
    public string? RejectReason(nint hwnd, bool allowOtherDesktop = false)
    {
        if (!Native.IsWindow(hwnd))
            return "window no longer exists";
        if (!Native.IsWindowVisible(hwnd))
            return "not visible";
        if (Native.IsIconic(hwnd))
            return "minimized";
        if (Native.GetAncestor(hwnd, Native.GA_ROOT) != hwnd)
            return "not a top-level window";
        if (Native.GetWindow(hwnd, Native.GW_OWNER) != 0)
            return $"owned by {SnapDriver.Hex(Native.GetWindow(hwnd, Native.GW_OWNER))} (dialog/popup)";

        long style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE);
        long exStyle = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
        if ((style & Native.WS_THICKFRAME) == 0)
            return $"not resizable (no WS_THICKFRAME, style 0x{style:X8})";
        if ((style & Native.WS_CAPTION) != Native.WS_CAPTION)
            return $"no standard title bar (WS_CAPTION incomplete, style 0x{style:X8})";
        if ((exStyle & Native.WS_EX_TOOLWINDOW) != 0)
            return $"tool window (WS_EX_TOOLWINDOW, exstyle 0x{exStyle:X8})";
        if ((exStyle & Native.WS_EX_NOACTIVATE) != 0)
            return $"cannot be activated (WS_EX_NOACTIVATE, exstyle 0x{exStyle:X8})";
        if (Native.GetWindowTextLength(hwnd) == 0)
            return "empty title";
        string cls = ClassName(hwnd);
        if (ExcludedClasses.Contains(cls))
            return $"excluded window class {cls}";

        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _ownPid)
            return "belongs to winwm";
        string? exe = ProcessName(pid);
        if (exe is null)
            return $"process {pid} cannot be queried";
        if (ExcludedSystemProcesses.Contains(exe))
            return $"system process {exe}";
        if (excludedProcesses().Contains(exe))
            return $"{exe} is in the exclusion list (settings)";

        if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out int cloak, sizeof(int)) == 0 && cloak != 0)
        {
            // Only shell-cloaked windows on another desktop are real; app-cloaked = suspended UWP ghost.
            if (!allowOtherDesktop || cloak != DWM_CLOAKED_SHELL)
                return $"cloaked by DWM (value {cloak})";
            int d = vda.WindowDesktop(hwnd);
            if (d < 0 || d == vda.Current)
                return $"cloaked by DWM (value {cloak}, desktop {d + 1})";
        }
        if (vda.IsPinned(hwnd))
            return "pinned to all desktops";
        if (!_selfElevated && Elevation.IsProcessElevated(pid) != false)
            return "runs as administrator (start winwm as administrator to tile it)";
        return null;
    }

    public static string ClassName(nint hwnd)
    {
        char[] buf = new char[256];
        int n = Native.GetClassName(hwnd, buf, buf.Length);
        return new string(buf, 0, n);
    }

    public static string? ProcessName(uint pid)
    {
        nint h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == 0)
            return null;
        try
        {
            char[] buf = new char[1024];
            int size = buf.Length;
            return Native.QueryFullProcessImageName(h, 0, buf, ref size)
                ? Path.GetFileName(new string(buf, 0, size))
                : null;
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }
}

internal static class Elevation
{
    /// <summary>True/false if known; null if the process cannot be queried (treated as elevated).</summary>
    public static bool? IsProcessElevated(uint pid)
    {
        nint proc = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (proc == 0)
            return null;
        try
        {
            if (!Native.OpenProcessToken(proc, Native.TOKEN_QUERY, out nint token))
                return null;
            try
            {
                return Native.GetTokenInformation(token, Native.TokenElevation, out int elevated, sizeof(int), out _)
                    ? elevated != 0
                    : null;
            }
            finally
            {
                Native.CloseHandle(token);
            }
        }
        finally
        {
            Native.CloseHandle(proc);
        }
    }
}
