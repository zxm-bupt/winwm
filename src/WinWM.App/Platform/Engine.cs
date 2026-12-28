using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using WinWM.Core;

namespace WinWM.App.Platform;

/// <summary>
/// Runs everything on one dedicated STA thread: WinEvent hooks, a message-only window for timers
/// and cross-thread requests, and the <see cref="TilingState"/>. WinEvent callbacks are delivered
/// on this thread while it pumps messages, so no locking is needed; nested pumping (COM calls to
/// Explorer) is guarded so that state changes never run re-entrantly.
/// </summary>
internal sealed class Engine : IDisposable
{
    private const uint WM_RUN = Native.WM_APP + 1;
    private const uint WM_STOP = Native.WM_APP + 2;
    private const nuint TimerEvents = 1, TimerPlacement = 2, TimerPoll = 3;
    private const uint EventDelayMs = 120, EventMaxDelayMs = 500, PlacementDelayMs = 350, PollMs = 250;
    private const uint RetryWhileBusyMs = 50;
    /// <summary>Events caused by our own actions can arrive a little after we finish.</summary>
    private const uint SuppressAfterMs = 400;

    private static readonly (uint Min, uint Max)[] HookRanges =
    [
        (Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND),
        (Native.EVENT_SYSTEM_MOVESIZESTART, Native.EVENT_SYSTEM_MOVESIZEEND),
        (Native.EVENT_SYSTEM_MINIMIZESTART, Native.EVENT_SYSTEM_MINIMIZEEND),
        (Native.EVENT_OBJECT_DESTROY, Native.EVENT_OBJECT_HIDE),
        (Native.EVENT_OBJECT_LOCATIONCHANGE, Native.EVENT_OBJECT_LOCATIONCHANGE),
        (Native.EVENT_OBJECT_UNCLOAKED, Native.EVENT_OBJECT_UNCLOAKED),
        (Native.EVENT_SYSTEM_SWITCHSTART, Native.EVENT_SYSTEM_SWITCHEND), // Alt+Tab / Win+Tab switcher
    ];

    private readonly Func<IReadOnlySet<string>> _excluded;
    private readonly ConcurrentQueue<Action> _requests = new();
    private readonly List<(uint Event, nint Hwnd, nint PreviousForeground)> _queue = [];
    private readonly HashSet<nint> _pendingPlacement = [];
    private readonly List<nint> _hooks = [];
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;

    // Kept as fields so the GC never collects delegates that native code calls.
    private Native.WinEventProc? _winEventProc;
    private Native.WndProc? _wndProc;

    private volatile nint _msgWnd;
    private VirtualDesktops? _vda;
    private WindowsBackend? _backend;
    private WindowFilter? _filter;
    private TilingState? _state;
    private uint _firstPendingTick;
    private bool _inMoveSize;

    // Alt+Tab: Windows fires SWITCHSTART when the switcher opens and SWITCHEND when it closes
    // (the window is activated right then). A foreground change shortly after SWITCHEND is an
    // Alt+Tab, which - unlike a close-induced activation - moves the window into the half slot.
    private uint? _lastSwitchEndTick;
    private const uint AltTabWindowMs = 600;
    private nint _lastForeground; // every foreground change, including unmanaged windows (Task View, ...)

    /// <summary>Shell switcher surfaces: the foreground right before a Win+Tab choice is Task View.</summary>
    private static readonly HashSet<string> SwitcherClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "MultitaskingViewFrame",        // Task View (Win+Tab), Windows 10/11
        "XamlExplorerHostIslandWindow", // Win11 shell XAML host used by the switcher
    };
    private int _lastDesktop = -1, _lastCount = -1;

    private readonly OwnEventWindow _own = new(SuppressAfterMs);
    private bool _runPending;

    public bool Paused { get; private set; }

    private DesktopSnapshot? _lastSnapshot;

    /// <summary>Window counts per desktop changed. Raised on the engine thread.</summary>
    public event Action<DesktopSnapshot>? SnapshotChanged;

    /// <summary>Raised on the engine thread; handlers must marshal to the UI thread.</summary>
    public event Action<string>? Error;
    public event Action<bool>? PausedChanged;

    public Engine(Func<IReadOnlySet<string>> excludedProcesses)
    {
        _excluded = excludedProcesses;
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "winwm-engine" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    /// <summary>Starts the engine; throws if initialization (DLL, hooks, first scan) fails.</summary>
    public Task StartAsync()
    {
        _thread.Start();
        return _started.Task;
    }

    /// <summary>Runs an action on the engine thread (queued until the engine has started).</summary>
    public void Post(Action action)
    {
        _requests.Enqueue(action);
        if (_msgWnd != 0)
            Native.PostMessage(_msgWnd, WM_RUN, 0, 0);
    }

    public void SetPaused(bool paused) => Post(() =>
    {
        if (Paused == paused)
            return;
        Paused = paused;
        ResetTransient();
        if (!paused)
            Rebuild();
        PausedChanged?.Invoke(paused);
        Log.Info(paused ? "paused" : "resumed");
    });

    public void Retile() => Post(Rebuild);

    /// <summary>Switches to a virtual desktop (indicator click); pending layouts there are applied.</summary>
    public void SwitchDesktop(int index) => Post(() =>
    {
        if (_vda is null || _backend is null || index < 0 || index >= _vda.Count || index == _vda.Current)
            return;
        if (Paused)
        {
            _vda.GoTo(index);
            return;
        }
        _backend.SwitchTo(index);
        SyncDesktops();
    });

    public void PinWindow(nint hwnd) => Post(() =>
    {
        bool pinned = _vda?.Pin(hwnd) ?? false;
        Log.Info($"indicator {SnapDriver.Hex(hwnd)} pinned to all desktops: {pinned}");
    });

    /// <summary>Raises <see cref="SnapshotChanged"/> if desktops or window counts changed.</summary>
    private void PublishSnapshot()
    {
        try
        {
            if (_state is null || _vda is null)
                return;
            int count = _vda.Count, cur = _vda.Current;
            if (count < 1 || cur < 0)
                return;
            DesktopSnapshot snap = _state.Snapshot(count, cur, Paused);
            if (snap.Equals(_lastSnapshot))
                return;
            _lastSnapshot = snap;
            SnapshotChanged?.Invoke(snap);
        }
        catch (Exception ex)
        {
            Log.Error("publishing desktop snapshot failed", ex);
        }
    }

    /// <summary>Logs everything winwm knows about the foreground window; <paramref name="done"/> gets a summary.</summary>
    public void DiagnoseForeground(Action<string> done) => Post(() =>
    {
        nint hwnd = Native.GetForegroundWindow();
        string summary;
        try
        {
            summary = Diagnose(hwnd);
        }
        catch (Exception ex)
        {
            Log.Error($"diagnose {SnapDriver.Hex(hwnd)} failed", ex);
            summary = $"诊断失败：{ex.Message}";
        }
        done(summary);
    });

    private string Diagnose(nint hwnd)
    {
        if (hwnd == 0 || _filter is null || _vda is null || _state is null || _backend is null)
            return "没有前台窗口";
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        string exe = WindowFilter.ProcessName(pid) ?? "?";
        char[] buf = new char[512];
        string title = new(buf, 0, Native.GetWindowText(hwnd, buf, buf.Length));
        long style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE);
        long exStyle = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
        Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out int cloak, sizeof(int));
        Native.GetWindowRect(hwnd, out Native.RECT outer);
        Rect work = _backend.Driver.WorkArea();
        Rect frame = SnapDriver.Frame(hwnd);
        string? reject = _filter.RejectReason(hwnd);
        int model = _state.DesktopOf(hwnd);

        var lines = new List<string>
        {
            $"hwnd={SnapDriver.Hex(hwnd)} exe={exe} pid={pid} class={WindowFilter.ClassName(hwnd)}",
            $"title=\"{title}\"",
            $"style=0x{style:X8} exstyle=0x{exStyle:X8} visible={Native.IsWindowVisible(hwnd)} " +
                $"minimized={Native.IsIconic(hwnd)} maximized={Native.IsZoomed(hwnd)} cloak={cloak}",
            $"root={SnapDriver.Hex(Native.GetAncestor(hwnd, Native.GA_ROOT))} owner={SnapDriver.Hex(Native.GetWindow(hwnd, Native.GW_OWNER))} " +
                $"hung={SnapDriver.IsHung(hwnd)} elevated={Elevation.IsProcessElevated(pid)?.ToString() ?? "unknown"} " +
                $"winwmElevated={SystemChecks.IsElevated()}",
            $"desktop={_vda.WindowDesktop(hwnd) + 1}/{_vda.Count} current={_vda.Current + 1} pinned={_vda.IsPinned(hwnd)}",
            $"windowRect={outer.Left},{outer.Top},{outer.Right},{outer.Bottom} frame={frame} work={work}",
            $"snapState={_backend.Driver.Observe(hwnd, work)} arranged={WindowArrangement.IsArranged(hwnd, work)} " +
                $"slotByGeometry={Layout.Classify(frame, work)?.ToString() ?? "none"}",
            $"tileable={(reject is null ? "yes" : "NO: " + reject)}",
            $"managed={_state.IsManaged(hwnd)}" + (model >= 0
                ? $" modelDesktop={model + 1} index={_state.Desktops[model].Windows.IndexOf(hwnd)} " +
                  $"of {_state.Desktops[model].Windows.Count} mirrored={_state.Desktops[model].Mirrored}"
                : ""),
        };
        Log.Info("diagnose:" + Environment.NewLine + "    " + string.Join(Environment.NewLine + "    ", lines));

        string status = reject is not null ? $"不会被平铺：{reject}"
            : _state.IsManaged(hwnd) ? "正在被平铺"
            : "符合条件，但当前未被平铺（可尝试“重新平铺”）";
        return $"{exe}｜{WindowFilter.ClassName(hwnd)}\n{status}\n详情已写入日志。";
    }

    /// <summary>Runs <paramref name="work"/> on the engine thread with tiling suspended, then re-syncs.</summary>
    public void RunExclusive(Action<SnapDriver> work, Action done) => Post(() =>
    {
        bool wasPaused = Paused;
        Paused = true;
        try
        {
            _backend!.Acted = true; // the self-test moves and focuses windows
            work(_backend.Driver);
        }
        catch (Exception ex)
        {
            Log.Error("exclusive task failed", ex);
        }
        finally
        {
            Paused = wasPaused;
            ResetTransient();
            done();
        }
        if (!wasPaused)
            Rebuild(); // windows may have opened or closed meanwhile
    });

    private void ResetTransient()
    {
        _queue.Clear();
        _pendingPlacement.Clear();
        _firstPendingTick = 0;
        _inMoveSize = false;
    }

    private void ThreadMain()
    {
        try
        {
            Initialize();
            _started.SetResult();
        }
        catch (Exception ex)
        {
            _started.SetException(ex);
            return;
        }

        while (Native.GetMessage(out Native.MSG msg, 0, 0, 0) > 0)
        {
            Native.TranslateMessage(ref msg);
            Native.DispatchMessage(ref msg);
        }
        Shutdown();
    }

    private void Initialize()
    {
        _wndProc = WndProc;
        var wc = new Native.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = Native.GetModuleHandle(null),
            lpszClassName = "winwm.engine",
        };
        if (Native.RegisterClassEx(ref wc) == 0)
            throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastWin32Error()})");

        _vda = new VirtualDesktops();
        Log.Info($"VirtualDesktopAccessor: {_vda.LoadedFrom}; desktops={_vda.Count}; IsWindowArranged={WindowArrangement.HasApi}");
        _filter = new WindowFilter(_vda, _excluded);
        var driver = new SnapDriver(TransitionStore.Load(), SystemChecks.SnapEnabled);
        Log.Info($"snap transitions: {driver.Table.LearnedCount} learned");
        _backend = new WindowsBackend(_vda, driver, _filter, TransitionStore.Save);
        _state = new TilingState(_backend);

        RunBusy(Rebuild, rethrow: true);

        // Created after the state is complete, so no request runs against a half-built engine;
        // hooks come after the window because their handler arms timers on it.
        _msgWnd = Native.CreateWindowEx(0, wc.lpszClassName, "", 0, 0, 0, 0, 0, Native.HWND_MESSAGE, 0, wc.hInstance, 0);
        if (_msgWnd == 0)
            throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastWin32Error()})");

        _winEventProc = OnWinEvent;
        foreach ((uint min, uint max) in HookRanges)
        {
            nint h = Native.SetWinEventHook(min, max, 0, _winEventProc, 0, 0,
                Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
            if (h == 0)
                throw new InvalidOperationException($"SetWinEventHook 0x{min:X} failed");
            _hooks.Add(h);
        }
        Native.SetTimer(_msgWnd, TimerPoll, PollMs, 0);
        Native.PostMessage(_msgWnd, WM_RUN, 0, 0); // drain requests posted before we were ready
    }

    public void Dispose()
    {
        if (_msgWnd != 0 && _thread.IsAlive)
        {
            Native.PostMessage(_msgWnd, WM_STOP, 0, 0);
            _thread.Join(2000);
        }
    }

    private void Shutdown()
    {
        foreach (nint h in _hooks)
            Native.UnhookWinEvent(h);
        _hooks.Clear();
        Native.DestroyWindow(_msgWnd);
    }

    // ---- Message handling ------------------------------------------------------------------

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        // Exceptions must never cross back into native code: that terminates the process.
        try
        {
            switch (msg)
            {
                case WM_RUN:
                    if (_own.Busy)
                    {
                        _runPending = true; // nested pump inside an operation: run afterwards
                        return 0;
                    }
                    while (_requests.TryDequeue(out Action? a))
                        RunBusy(a);
                    return 0;
                case WM_STOP:
                    Native.PostQuitMessage(0);
                    return 0;
                case Native.WM_TIMER:
                    OnTimer((nuint)wParam);
                    return 0;
            }
        }
        catch (Exception ex)
        {
            Log.Error("WndProc failed", ex);
            return 0;
        }
        return Native.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void OnTimer(nuint id)
    {
        if (_own.Busy)
        {
            if (id != TimerPoll)
                Native.SetTimer(_msgWnd, id, RetryWhileBusyMs, 0); // retry once the operation is done
            return;
        }
        if (id == TimerEvents)
        {
            Native.KillTimer(_msgWnd, TimerEvents);
            RunBusy(ProcessQueue);
        }
        else if (id == TimerPlacement)
        {
            Native.KillTimer(_msgWnd, TimerPlacement);
            RunBusy(ProcessPlacements);
        }
        else if (id == TimerPoll)
        {
            if (Paused)
                PublishSnapshot(); // keep the indicator's current desktop right while paused
            else
                RunBusy(PollDesktops);
        }
    }

    /// <summary>WinEvent callback: keep it cheap; real work happens in the debounced timers.</summary>
    private void OnWinEvent(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            if (ev == Native.EVENT_SYSTEM_SWITCHEND)
                _lastSwitchEndTick = Native.GetTickCount();
            nint previous = 0;
            if (ev == Native.EVENT_SYSTEM_FOREGROUND && hwnd != 0)
            {
                previous = _lastForeground;
                _lastForeground = hwnd; // tracked for everything, so Task View -> window is visible
            }
            if (hwnd == 0 || idObject != Native.OBJID_WINDOW || idChild != Native.CHILDID_SELF || _state is null)
                return;
            HandleWinEvent(ev, hwnd, time, previous);
        }
        catch (Exception ex)
        {
            Log.Error("WinEvent callback failed", ex);
        }
    }

    private void HandleWinEvent(uint ev, nint hwnd, uint time, nint previousForeground)
    {
        // Track drags even while paused so the flag can never get stuck.
        if (ev == Native.EVENT_SYSTEM_MOVESIZESTART)
        {
            _inMoveSize = true;
            return;
        }
        if (ev == Native.EVENT_SYSTEM_MOVESIZEEND)
        {
            _inMoveSize = false;
            if (!Paused && _state!.IsManaged(hwnd) && !IsOwnEvent(time))
                SchedulePlacement(hwnd);
            return;
        }
        if (Paused)
            return;

        switch (ev)
        {
            case Native.EVENT_OBJECT_LOCATIONCHANGE:
                if (!_inMoveSize && _state!.IsManaged(hwnd) && !IsOwnEvent(time))
                    SchedulePlacement(hwnd);
                return;
            case Native.EVENT_SYSTEM_FOREGROUND:
                if (!_state!.IsManaged(hwnd) || IsOwnEvent(time))
                    return;
                break;
            case Native.EVENT_OBJECT_DESTROY or Native.EVENT_OBJECT_HIDE or Native.EVENT_SYSTEM_MINIMIZESTART:
                if (!_state!.IsManaged(hwnd))
                    return;
                break;
            default: // SHOW, UNCLOAKED, MINIMIZEEND: candidate new window
                if (_state!.IsManaged(hwnd) || !WindowFilter.IsRootUnowned(hwnd))
                    return;
                break;
        }

        _queue.Add((ev, hwnd, previousForeground));
        uint now = Native.GetTickCount();
        if (_firstPendingTick == 0)
            _firstPendingTick = now;
        if (now - _firstPendingTick < EventMaxDelayMs) // debounce, but never starve
            Native.SetTimer(_msgWnd, TimerEvents, EventDelayMs, 0);
    }

    /// <summary>True if the event was caused by our own moves/focus changes (see <see cref="OwnEventWindow"/>).</summary>
    private bool IsOwnEvent(uint eventTime) => _own.IsOwn(eventTime);

    private void SchedulePlacement(nint hwnd)
    {
        _pendingPlacement.Add(hwnd);
        Native.SetTimer(_msgWnd, TimerPlacement, PlacementDelayMs, 0);
    }

    private void ProcessQueue()
    {
        var batch = _queue.ToArray();
        _queue.Clear();
        _firstPendingTick = 0;
        if (Paused || _state is null)
            return;

        SyncDesktops(); // pick up Win+Ctrl+D before placing new windows

        // Closing a window makes Windows activate the next one, and that FOREGROUND event often
        // arrives before the HIDE/DESTROY. Handled in order, it looked like a click on the remaining
        // quarter and started a 3-window focus swap before the 3 -> 2 relayout. So removals run
        // first, and focus changes caused by a close are dropped.
        bool removed = false;
        foreach ((uint ev, nint hwnd, _) in batch)
        {
            if (ev is Native.EVENT_OBJECT_DESTROY or Native.EVENT_OBJECT_HIDE or Native.EVENT_SYSTEM_MINIMIZESTART
                && _state.IsManaged(hwnd) && IsGone(ev, hwnd))
            {
                Log.Info($"remove {Describe(hwnd)} (event 0x{ev:X})");
                _state.Remove(hwnd);
                removed = true;
            }
        }

        foreach ((uint ev, nint hwnd, nint previousForeground) in batch)
        {
            switch (ev)
            {
                case Native.EVENT_OBJECT_DESTROY or Native.EVENT_OBJECT_HIDE or Native.EVENT_SYSTEM_MINIMIZESTART:
                    break; // handled above
                case Native.EVENT_SYSTEM_FOREGROUND:
                    if (removed)
                    {
                        Log.Debug($"focus {Describe(hwnd)} ignored: caused by a window closing");
                        break;
                    }
                    if (ClosingOnDesktopOf(hwnd) is nint closing)
                    {
                        // Its HIDE/DESTROY has not arrived yet (e.g. Office closes slowly).
                        Log.Debug($"focus {Describe(hwnd)} ignored: {SnapDriver.Hex(closing)} is closing");
                        break;
                    }
                    // Only a real click on the window rearranges the 3-window layout. Focus changes
                    // caused by closing a window (or Alt+Tab) arrive without a click and are ignored.
                    bool stillForeground = Native.IsWindow(hwnd) && Native.GetForegroundWindow() == hwnd;
                    uint now = Native.GetTickCount();
                    bool altTab = _lastSwitchEndTick is uint ended && now - ended <= AltTabWindowMs;
                    bool taskView = IsSwitcherSurface(previousForeground);
                    if (FocusGate.SkipReason(IsClickOnWindow(hwnd), altTab || taskView, stillForeground,
                            removalPending: false, closingOnDesktop: false) is string reason)
                    {
                        Log.Debug($"focus {Describe(hwnd)} ignored: {reason} " +
                                  $"(prev {DescribeOrNone(previousForeground)}, clicked={IsClickOnWindow(hwnd)}, altTab={altTab}, taskView={taskView})");
                        break;
                    }
                    if (_state.OnFocus(hwnd))
                    {
                        Log.Info("window moved between desktops externally; rebuilding");
                        Rebuild();
                    }
                    break;
                default:
                    if (_state.IsManaged(hwnd))
                        break;
                    if (_filter!.RejectReason(hwnd) is string why)
                    {
                        // Only real-looking windows: skips tooltips/menus that are invisible again.
                        if (Log.DebugEnabled && Native.IsWindowVisible(hwnd) && Native.GetWindowTextLength(hwnd) > 0)
                            Log.Debug($"not tiled {Describe(hwnd)}: {why}");
                        break;
                    }
                    SnapDriver.WaitReady(hwnd); // let the app finish placing its own window
                    if (!_filter.IsTileable(hwnd)) // splash screens vanish within this time
                        break;
                    Log.Info($"add {Describe(hwnd)}");
                    if (!_state.Add(hwnd))
                        Log.Warn($"could not tile {Describe(hwnd)}");
                    break;
            }
        }
        SyncDesktops();
    }

    /// <summary>
    /// The user clicked the window itself: the pointer is inside it and not over a title-bar button.
    /// Clicking Close on an inactive window activates it first (a FOREGROUND event with the pointer
    /// inside the window); that must not count as a click and start a focus swap before it closes.
    /// </summary>
    private static bool IsClickOnWindow(nint hwnd)
    {
        if (!Native.GetCursorPos(out Native.POINT pt) || !Native.GetWindowRect(hwnd, out Native.RECT r))
            return false;
        if (pt.X < r.Left || pt.X >= r.Right || pt.Y < r.Top || pt.Y >= r.Bottom)
            return false;
        if (IsCaptionButtonCorner(hwnd, pt))
            return false; // close/minimize/maximize of an app-drawn title bar (e.g. Windows 11 Explorer)
        nint lParam = (pt.Y << 16) | (pt.X & 0xFFFF);
        if (Native.SendMessageTimeout(hwnd, Native.WM_NCHITTEST, 0, lParam, Native.SMTO_ABORTIFHUNG, 200, out nint hit) == 0)
            return false; // no answer: do not rearrange for it
        return hit is not (Native.HTCLOSE or Native.HTMINBUTTON or Native.HTMAXBUTTON
            or Native.HTSYSMENU or Native.HTHELP);
    }

    /// <summary>
    /// Top-right corner where the minimize / maximize / close buttons sit. Apps that draw their own
    /// title bar (Windows 11 File Explorer, browsers, WinUI apps) report HTCLIENT for these buttons
    /// in WM_NCHITTEST, so the hit test alone cannot tell them apart from a click on the content.
    /// </summary>
    private static bool IsCaptionButtonCorner(nint hwnd, Native.POINT pt)
    {
        Rect frame = SnapDriver.Frame(hwnd);
        double scale = Math.Max(1.0, Native.GetDpiForWindow(hwnd) / 96.0);
        int height = (int)(36 * scale); // caption buttons are ~32 DIP high, a little margin
        int width = (int)(150 * scale); // 3 buttons x ~46 DIP + margin
        return pt.Y <= frame.Top + height && pt.X >= frame.Right - width;
    }

    private static bool IsSwitcherSurface(nint hwnd) =>
        hwnd != 0 && Native.IsWindow(hwnd) && SwitcherClasses.Contains(WindowFilter.ClassName(hwnd));

    /// <summary>A managed window on the same desktop that is already gone, hidden or minimized.</summary>
    private nint? ClosingOnDesktopOf(nint hwnd)
    {
        int d = _state!.DesktopOf(hwnd);
        if (d < 0)
            return null;
        foreach (nint w in _state.Desktops[d].Windows)
            if (w != hwnd && (!Native.IsWindow(w) || !Native.IsWindowVisible(w) || Native.IsIconic(w)))
                return w;
        return null;
    }

    private static bool IsGone(uint ev, nint hwnd) => ev switch
    {
        Native.EVENT_OBJECT_DESTROY => !Native.IsWindow(hwnd),
        Native.EVENT_OBJECT_HIDE => !Native.IsWindow(hwnd) || !Native.IsWindowVisible(hwnd),
        _ => !Native.IsWindow(hwnd) || Native.IsIconic(hwnd),
    };

    private void ProcessPlacements()
    {
        if (Paused || _state is null || _backend is null)
            return;
        if (_inMoveSize || (Native.GetAsyncKeyState(Native.VK_LBUTTON) & 0x8000) != 0)
        {
            Native.SetTimer(_msgWnd, TimerPlacement, PlacementDelayMs, 0); // still dragging
            return;
        }
        var windows = _pendingPlacement.ToArray();
        _pendingPlacement.Clear();
        Rect work = _backend.Driver.WorkArea();
        foreach (nint hwnd in windows)
        {
            if (!_state.IsManaged(hwnd) || !Native.IsWindow(hwnd) || Native.IsIconic(hwnd))
                continue;
            bool zoomed = Native.IsZoomed(hwnd);
            Slot? slot = zoomed ? Slot.Full : Layout.Classify(SnapDriver.Frame(hwnd), work);
            Log.Debug($"placement {Describe(hwnd)} -> {slot?.ToString() ?? "free"}{(zoomed ? " (maximized)" : "")}");
            _state.OnManualPlacement(hwnd, slot, zoomed);
        }
    }

    private void PollDesktops()
    {
        if (_vda is null)
            return;
        int cur = _vda.Current, count = _vda.Count;
        if (cur < 0 || count < 1)
            return; // Explorer restarting: VDA temporarily unavailable
        if (cur == _lastDesktop && count == _lastCount)
            return;
        Log.Info($"desktops changed: current {_lastDesktop + 1} -> {cur + 1}, count {_lastCount} -> {count}");
        SyncDesktops();
    }

    /// <summary>Applies pending layouts / desktop changes and caches the observed desktop state.</summary>
    private void SyncDesktops()
    {
        if (_state is null || _vda is null || _vda.Count < 1 || _vda.Current < 0)
            return;
        if (_state.OnDesktopsChanged())
        {
            Log.Info("desktop removed externally; rebuilding");
            Rebuild();
        }
        _lastDesktop = _vda.Current;
        _lastCount = _vda.Count;
    }

    private void Rebuild()
    {
        if (_state is null || _backend is null || _vda is null || _vda.Count < 1)
            return;
        var windows = _backend.ScanWindows();
        _state.Rebuild(windows);
        _lastDesktop = _vda.Current;
        _lastCount = _vda.Count;
        Log.Info($"rebuild: {_state.ManagedCount} windows on {_state.Desktops.Count} desktops");
    }

    /// <summary>
    /// Runs an operation, marking everything it causes as our own. Any failure pauses tiling
    /// (state may be inconsistent); resuming rebuilds.
    /// </summary>
    private void RunBusy(Action action, bool rethrow = false)
    {
        bool outermost = !_own.Busy;
        if (outermost && _backend is not null)
            _backend.Acted = false;
        _own.Begin(Native.GetTickCount());
        try
        {
            action();
        }
        catch (Exception ex) when (!rethrow)
        {
            Log.Error("engine error; pausing", ex);
            Paused = true;
            ResetTransient();
            PausedChanged?.Invoke(true);
            Error?.Invoke(ex.Message);
        }
        finally
        {
            // Only operations that actually moved or focused something suppress events;
            // the idle 250 ms desktop poll must not (it used to swallow every focus change).
            _own.End(Native.GetTickCount(), acted: _backend?.Acted ?? true);
            if (outermost)
            {
                PublishSnapshot();
                if (_runPending && _msgWnd != 0)
                {
                    _runPending = false;
                    Native.PostMessage(_msgWnd, WM_RUN, 0, 0);
                }
            }
        }
    }

    private static string DescribeOrNone(nint hwnd) => hwnd == 0 ? "none" : Describe(hwnd);

    private static string Describe(nint hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        return $"{SnapDriver.Hex(hwnd)} [{WindowFilter.ProcessName(pid) ?? "?"}|{WindowFilter.ClassName(hwnd)}]";
    }
}
