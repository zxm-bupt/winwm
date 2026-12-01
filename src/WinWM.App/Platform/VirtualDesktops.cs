using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace WinWM.App.Platform;

/// <summary>
/// Wrapper over VirtualDesktopAccessor.dll (github.com/Ciantic/VirtualDesktopAccessor), which
/// uses undocumented COM interfaces. Desktop numbers are 0-based. Call from the engine thread.
/// A copy of the DLL placed next to winwm.exe overrides the embedded one, so a newer Windows
/// build can be supported by dropping in a newer DLL.
/// </summary>
internal sealed unsafe class VirtualDesktops
{
    private const string DllName = "VirtualDesktopAccessor.dll";

    private readonly delegate* unmanaged<int> _getCurrent;
    private readonly delegate* unmanaged<int> _getCount;
    private readonly delegate* unmanaged<int, int> _goTo;
    private readonly delegate* unmanaged<nint, int> _windowDesktop;
    private readonly delegate* unmanaged<nint, int, int> _moveWindow;
    private readonly delegate* unmanaged<nint, int> _isPinned;
    private readonly delegate* unmanaged<nint, int> _pin;
    private readonly delegate* unmanaged<int> _create;
    private readonly delegate* unmanaged<int, int, int> _remove;

    public string LoadedFrom { get; }

    public VirtualDesktops()
    {
        LoadedFrom = ResolveDllPath();
        nint lib = NativeLibrary.Load(LoadedFrom);
        _getCurrent = (delegate* unmanaged<int>)Export(lib, "GetCurrentDesktopNumber");
        _getCount = (delegate* unmanaged<int>)Export(lib, "GetDesktopCount");
        _goTo = (delegate* unmanaged<int, int>)Export(lib, "GoToDesktopNumber");
        _windowDesktop = (delegate* unmanaged<nint, int>)Export(lib, "GetWindowDesktopNumber");
        _moveWindow = (delegate* unmanaged<nint, int, int>)Export(lib, "MoveWindowToDesktopNumber");
        _isPinned = (delegate* unmanaged<nint, int>)Export(lib, "IsPinnedWindow");
        _pin = NativeLibrary.TryGetExport(lib, "PinWindow", out nint pin) ? (delegate* unmanaged<nint, int>)pin : null;
        _create = (delegate* unmanaged<int>)Export(lib, "CreateDesktop");
        _remove = (delegate* unmanaged<int, int, int>)Export(lib, "RemoveDesktop");

        if (Count < 1)
            throw new InvalidOperationException(
                "VirtualDesktopAccessor 无法读取虚拟桌面（可能与当前 Windows 版本不兼容）。" +
                $"可将新版 {DllName} 放到 winwm.exe 同目录覆盖内置版本。");
    }

    public int Current => _getCurrent();
    public int Count => _getCount();
    public int WindowDesktop(nint hwnd) => _windowDesktop(hwnd);
    public bool IsPinned(nint hwnd) => _isPinned(hwnd) == 1;

    /// <summary>Shows the window on all desktops. False if the shell does not track it (e.g. tool windows).</summary>
    public bool Pin(nint hwnd)
    {
        if (_pin == null)
            return false;
        _pin(hwnd);
        return IsPinned(hwnd);
    }

    public bool GoTo(int n) => _goTo(n) >= 0;

    public bool MoveWindow(nint hwnd, int n)
    {
        if (WindowDesktop(hwnd) == n)
            return true;
        _moveWindow(hwnd, n);
        return WindowDesktop(hwnd) == n; // verify: the return code is not reliable for all windows
    }

    public bool Create()
    {
        int before = Count;
        _create();
        return Count > before;
    }

    public bool Remove(int n, int fallback)
    {
        int before = Count;
        _remove(n, fallback);
        return Count < before;
    }

    private static nint Export(nint lib, string name) =>
        NativeLibrary.TryGetExport(lib, name, out nint p)
            ? p
            : throw new EntryPointNotFoundException($"{DllName} 缺少导出函数 {name}");

    private static string ResolveDllPath()
    {
        string beside = Path.Combine(AppContext.BaseDirectory, DllName);
        if (File.Exists(beside))
        {
            // When elevated, a DLL in a user-writable folder would let any process run as admin.
            if (Elevation.IsProcessElevated((uint)Environment.ProcessId) != true)
                return beside;
            Log.Warn($"running elevated: ignoring {beside}, using the embedded copy");
        }

        // Embedded copy: extract once per content hash so upgrades never reuse a stale DLL.
        Assembly asm = typeof(VirtualDesktops).Assembly;
        using Stream res = asm.GetManifestResourceStream(DllName)
            ?? throw new FileNotFoundException("内置的 " + DllName + " 资源缺失");
        byte[] bytes = new byte[res.Length];
        res.ReadExactly(bytes);
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..12];
        string dir = Path.Combine(AppPaths.DataDir, "native", hash);
        string path = Path.Combine(dir, DllName);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        return path;
    }
}
