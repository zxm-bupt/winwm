using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Threading;
using WinWM.App.Platform;
using WinWM.Core;

namespace WinWM.App;

/// <summary>
/// The desktop indicator as a layered child window of the taskbar (Shell_TrayWnd), so it moves
/// with the taskbar between z-bands (Start, Quick Settings), auto-hide and full-screen apps.
/// <para>
/// Runs on its own thread: a cross-process child attaches its thread's input queue to Explorer's,
/// which must not happen to the WPF UI thread (that broke the tray menu in 0.3.4). WPF only renders
/// a bitmap here (<see cref="IndicatorRenderer"/>); the window shows it with UpdateLayeredWindow.
/// </para>
/// <para>
/// After embedding, the window must be hit-testable at a pill for a few ticks (layered windows are
/// hit-tested by pixel alpha, so this also proves the bitmap is applied and not covered). Otherwise
/// <c>onFailure</c> is raised (on this thread) and the caller falls back to the overlay.
/// </para>
/// </summary>
internal sealed class EmbeddedIndicator : IDisposable
{
    private const uint WM_UPDATE = Native.WM_APP + 10;
    private const uint TickMs = 500;
    private const int CheckTicks = 6;
    private const double MarginDip = 12;

    private readonly Engine _engine;
    private readonly Action<string> _onFailure;
    private readonly Thread _thread;
    private readonly string _className = "winwm.indicator." + Guid.NewGuid().ToString("N");
    private readonly ManualResetEventSlim _started = new();
    private Native.WndProc? _wndProc; // kept alive: called from native code

    private volatile DesktopSnapshot? _snapshot;
    private volatile uint _threadId;
    private nint _hwnd, _taskbar;
    private IndicatorRenderer.Result? _rendered;
    private (bool Light, Color Accent, double Scale) _theme;
    private int _ticks, _misses;
    private bool _verified, _failed;

    public EmbeddedIndicator(Engine engine, Action<string> onFailure)
    {
        _engine = engine;
        _onFailure = onFailure;
        _thread = new Thread(Run) { IsBackground = true, Name = "winwm-indicator" };
        _thread.SetApartmentState(ApartmentState.STA); // WPF rendering needs STA
        _thread.Start();
        _started.Wait(2000);
    }

    /// <summary>Thread-safe.</summary>
    public void Update(DesktopSnapshot snapshot)
    {
        _snapshot = snapshot;
        if (_threadId != 0)
            Native.PostThreadMessage(_threadId, WM_UPDATE, 0, 0);
    }

    public void Dispose()
    {
        if (_threadId != 0)
            Native.PostThreadMessage(_threadId, Native.WM_QUIT, 0, 0);
        _thread.Join(2000);
    }

    private void Run()
    {
        _threadId = Native.GetCurrentThreadId();
        try
        {
            _wndProc = WndProc;
            var wc = new Native.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = Native.GetModuleHandle(null),
                lpszClassName = _className,
            };
            if (Native.RegisterClassEx(ref wc) == 0)
                throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastWin32Error()})");
            Native.SetTimer(0, 0, TickMs, 0); // thread timer: WM_TIMER with hwnd 0
            _started.Set();
            Tick();

            while (Native.GetMessage(out Native.MSG msg, 0, 0, 0) > 0)
            {
                if (msg.hwnd == 0 && msg.message == Native.WM_TIMER)
                    Guard(Tick);
                else if (msg.hwnd == 0 && msg.message == WM_UPDATE)
                    Guard(Render);
                else
                {
                    Native.TranslateMessage(ref msg);
                    Native.DispatchMessage(ref msg);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("embedded indicator thread failed", ex);
            Fail($"error: {ex.Message}");
        }
        finally
        {
            _started.Set();
            if (_hwnd != 0 && Native.IsWindow(_hwnd))
                Native.DestroyWindow(_hwnd);
            Dispatcher.CurrentDispatcher.InvokeShutdown(); // WPF objects were created on this thread
        }
    }

    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Error("embedded indicator error", ex);
            Fail($"error: {ex.Message}");
        }
    }

    /// <summary>Every 500 ms: (re)attach to the taskbar, follow theme/DPI, keep on top of siblings, verify.</summary>
    private void Tick()
    {
        if (_failed)
            return;
        nint taskbar = Native.FindWindow("Shell_TrayWnd", null);
        if (taskbar == 0)
            return; // Explorer restarting
        if (_hwnd == 0 || !Native.IsWindow(_hwnd) || taskbar != _taskbar)
        {
            Create(taskbar);
            return;
        }
        var theme = CurrentTheme();
        if (theme != _theme)
            Render();
        else
            Position();
        Verify();
    }

    private void Create(nint taskbar)
    {
        if (_hwnd != 0 && Native.IsWindow(_hwnd))
            Native.DestroyWindow(_hwnd);
        _hwnd = Native.CreateWindowEx((uint)Native.WS_EX_LAYERED, _className, "winwm indicator",
            (uint)(Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_CLIPSIBLINGS), 0, 0, 1, 1,
            taskbar, 0, Native.GetModuleHandle(null), 0);
        if (_hwnd == 0)
        {
            Fail($"CreateWindowEx in the taskbar failed ({Marshal.GetLastWin32Error()})");
            return;
        }
        _taskbar = taskbar;
        _rendered = null;
        _ticks = _misses = 0;
        _verified = false;
        Log.Info($"indicator embedded into taskbar {SnapDriver.Hex(taskbar)} as {SnapDriver.Hex(_hwnd)}");
        Render();
    }

    private (bool, Color, double) CurrentTheme()
    {
        uint dpi = _taskbar != 0 ? Native.GetDpiForWindow(_taskbar) : 96;
        return (TaskbarIndicator.TaskbarIsLight(), TaskbarIndicator.AccentColor(), (dpi == 0 ? 96 : dpi) / 96.0);
    }

    private void Render()
    {
        if (_failed || _hwnd == 0 || _snapshot is not { } s)
            return;
        _theme = CurrentTheme();
        IndicatorRenderer.Result r = IndicatorRenderer.Render(s, _theme.Light, _theme.Accent, _theme.Scale);
        _rendered = r;
        ApplyBitmap(r);
        Position();
    }

    private void ApplyBitmap(IndicatorRenderer.Result r)
    {
        var header = new Native.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = r.Width,
            biHeight = -r.Height, // top-down, matching the pixel buffer
            biPlanes = 1,
            biBitCount = 32,
        };
        nint screen = Native.GetDC(0);
        nint mem = Native.CreateCompatibleDC(screen);
        nint dib = Native.CreateDIBSection(screen, ref header, 0, out nint bits, 0, 0);
        try
        {
            if (dib == 0 || bits == 0)
                throw new InvalidOperationException("CreateDIBSection failed");
            Marshal.Copy(r.Pixels, 0, bits, r.Pixels.Length);
            nint old = Native.SelectObject(mem, dib);
            var size = new Native.SIZE { cx = r.Width, cy = r.Height };
            var src = new Native.POINT();
            var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
            bool ok = Native.UpdateLayeredWindow(_hwnd, screen, 0, ref size, mem, ref src, 0, ref blend, Native.ULW_ALPHA);
            Native.SelectObject(mem, old);
            if (!ok)
                throw new InvalidOperationException($"UpdateLayeredWindow failed ({Marshal.GetLastWin32Error()})");
        }
        finally
        {
            if (dib != 0)
                Native.DeleteObject(dib);
            Native.DeleteDC(mem);
            Native.ReleaseDC(0, screen);
        }
    }

    /// <summary>Left end of the taskbar, vertically centered; on top of the taskbar's own children.</summary>
    private void Position()
    {
        if (_hwnd == 0 || _rendered is not { } r)
            return;
        Native.GetClientRect(_taskbar, out Native.RECT client);
        int x = (int)(MarginDip * _theme.Scale);
        int y = Math.Max(0, (client.Bottom - r.Height) / 2);
        Native.SetWindowPos(_hwnd, 0 /* HWND_TOP */, x, y, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    /// <summary>For the first ticks with the taskbar on screen, our pixels must be what is under the first pill.</summary>
    private void Verify()
    {
        if (_verified || _rendered is not { } r || !Native.GetWindowRect(_hwnd, out Native.RECT rect))
            return;
        int sh = Native.GetSystemMetrics(Native.SM_CYSCREEN);
        if (rect.Top < 0 || rect.Bottom > sh)
            return; // taskbar slid away (auto-hide): cannot judge now
        _ticks++;
        nint hit = Native.WindowFromPoint(new Native.POINT { X = rect.Left + r.FirstPillCenterX, Y = rect.Top + r.Height / 2 });
        if (hit != _hwnd)
            _misses++;
        if (_ticks < CheckTicks)
            return;
        if (_misses == _ticks)
        {
            Fail($"embedded indicator is not visible (covered by {Describe(hit)})");
            return;
        }
        _verified = true;
        Log.Info($"indicator embedded and visible ({_ticks - _misses}/{_ticks} checks)");
    }

    private void Fail(string reason)
    {
        if (_failed)
            return;
        _failed = true;
        Log.Info($"indicator: {reason}; switching to overlay");
        if (_hwnd != 0 && Native.IsWindow(_hwnd))
            Native.DestroyWindow(_hwnd);
        _hwnd = 0;
        try
        {
            _onFailure(reason);
        }
        catch (Exception ex)
        {
            Log.Error("indicator fallback failed", ex);
        }
        Native.PostQuitMessage(0);
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            switch (msg)
            {
                case Native.WM_MOUSEACTIVATE:
                    return Native.MA_NOACTIVATE; // never take focus from the user's window
                case Native.WM_SETCURSOR:
                    Native.SetCursor(Native.LoadCursor(0, Native.IDC_HAND));
                    return 1;
                case Native.WM_LBUTTONUP:
                    int x = (short)(lParam & 0xFFFF);
                    int index = _rendered?.HitTest(x) ?? -1;
                    if (index >= 0)
                        _engine.SwitchDesktop(index);
                    return 0;
            }
        }
        catch (Exception ex)
        {
            Log.Error("indicator WndProc failed", ex);
        }
        return Native.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static string Describe(nint hwnd)
    {
        if (hwnd == 0)
            return "nothing";
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        return $"{SnapDriver.Hex(hwnd)} [{WindowFilter.ProcessName(pid) ?? "?"}|{WindowFilter.ClassName(hwnd)}]";
    }
}
