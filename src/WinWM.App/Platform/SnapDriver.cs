using System.Diagnostics;
using System.Runtime.InteropServices;
using WinWM.Core;

namespace WinWM.App.Platform;

/// <summary>How a window reached its slot.</summary>
internal enum SnapOutcome { AlreadyInPlace, Native, Fallback, Failed }

/// <summary>What the driver sees: the Snap state, plus the slot the window geometrically occupies.</summary>
internal readonly record struct Observed(SnapState State, Slot? Geometry, bool Reliable)
{
    public override string ToString() => Geometry is { } g && State == SnapState.Normal ? $"Normal@{g}" : State.ToString();
}

/// <summary>
/// Places windows with native Windows Snap: observe the window's real state, plan the shortest
/// Win+Arrow sequence with <see cref="SnapPlanner"/> (never through maximize or minimize), then
/// press one key at a time and verify. If a key does something unexpected the result is learned
/// and the rest is re-planned from where the window actually is. If no native path exists, the
/// window is placed directly with SetWindowPos at the same rectangle (no animation).
/// </summary>
internal sealed class SnapDriver(TransitionTable table, Func<bool> snapEnabled)
{
    private const int SettleTimeoutMs = 900;
    private const int PollMs = 25;
    private const int ModifierWaitMs = 1500;
    private const int ReadyTimeoutMs = 1000;
    /// <summary>Pause between individual key events, like a fast human typist.</summary>
    private const int KeyGapMs = 20;
    /// <summary>
    /// Win is held until the window reacts. Explorer handles Snap shortcuts asynchronously and
    /// drops them if Win is already released by then (measured: an all-at-once burst never snaps).
    /// </summary>
    private const int HoldWinMaxMs = 400;

    public TransitionTable Table { get; } = table;

    /// <summary>Set when a transition was learned; the owner persists the table and clears it.</summary>
    public bool TableChanged { get; set; }

    public Rect WorkArea()
    {
        Native.SystemParametersInfo(Native.SPI_GETWORKAREA, 0, out Native.RECT r, 0);
        return new Rect(r.Left, r.Top, r.Right, r.Bottom);
    }

    /// <summary>Visible frame (without the invisible resize borders).</summary>
    public static Rect Frame(nint hwnd)
    {
        if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT r,
                Marshal.SizeOf<Native.RECT>()) != 0)
            Native.GetWindowRect(hwnd, out r);
        return new Rect(r.Left, r.Top, r.Right, r.Bottom);
    }

    public Observed Observe(nint hwnd, Rect work)
    {
        if (Native.IsIconic(hwnd))
            return new Observed(SnapState.Minimized, null, true);
        if (Native.IsZoomed(hwnd))
            return new Observed(SnapState.Full, Slot.Full, true);
        Slot? geometry = Layout.Classify(Frame(hwnd), work);
        bool arranged = WindowArrangement.IsArranged(hwnd, work);
        bool reliable = WindowArrangement.HasApi;
        if (arranged && geometry is Slot g && g != Slot.Full)
            return new Observed(SnapStates.Of(g), g, reliable);
        return new Observed(SnapState.Normal, geometry, reliable);
    }

    /// <summary>
    /// In place if snapped there, or if a floating window already covers exactly that slot (placed
    /// by the fallback earlier): moving it again would only add an animation.
    /// </summary>
    public static bool Matches(Observed o, Slot target) =>
        o.State == SnapStates.Of(target)
        || (o.State == SnapState.Normal && target != Slot.Full && o.Geometry == target);

    public bool CanSnapNatively => snapEnabled();

    /// <summary>Key sequence that would be used, or null = direct placement. Empty = in place.</summary>
    public IReadOnlyList<SnapKey>? Plan(Observed o, Slot target) =>
        Matches(o, target) ? []
        : target == Slot.Full ? [SnapKey.Up] // nominal: maximizing is one native action
        : CanSnapNatively ? SnapPlanner.Plan(o.State, SnapStates.Of(target), Table)
        : null;

    public int Cost(nint hwnd, Slot target, Rect work) =>
        Plan(Observe(hwnd, work), target)?.Count ?? SnapPlanner.FallbackCost;

    /// <summary>Built-in defaults (measured on Win11), unaffected by what was learned at runtime.</summary>
    private static readonly TransitionTable Defaults = new();

    /// <summary>
    /// One designed choreography step: press the single key the built-in table gives for this move,
    /// ignoring learned transitions (Win+Arrow results depend on what else is on screen, so a learned
    /// result from another situation can turn a 1-key step into a detour). Nothing is learned here.
    /// Returns false if there is no single designed key or it did not land; the caller then falls
    /// back to <see cref="MoveTo"/>.
    /// </summary>
    public bool TryDesignedKey(nint hwnd, Slot target, Rect work)
    {
        if (!CanSnapNatively || !Native.IsWindow(hwnd) || Native.IsIconic(hwnd) || IsHung(hwnd))
            return false;
        Observed o = Observe(hwnd, work);
        if (Matches(o, target))
            return true;
        if (SnapPlanner.Plan(o.State, SnapStates.Of(target), Defaults) is not { Count: 1 } keys)
            return false;
        if (!SendWinArrow(hwnd, keys[0]))
            return false;
        Observed after = WaitTransition(hwnd, o, work);
        bool ok = Matches(after, target);
        if (ok)
            Log.Debug($"step {Hex(hwnd)} {o} -> {target}: Win+{keys[0]} -> {after}");
        else
            Log.Info($"step {Hex(hwnd)} {o} -> {target}: Win+{keys[0]} gave {after}, replanning");
        if (after.State == SnapState.Minimized)
        {
            // Win+Down can minimize depending on what else is on screen: undo before replanning.
            // The queued MINIMIZESTART is ignored because the window is no longer iconic when processed.
            Native.ShowWindow(hwnd, Native.SW_SHOWNOACTIVATE);
            WaitSettled(hwnd);
        }
        return ok;
    }

    public SnapOutcome MoveTo(nint hwnd, Slot target, Rect work)
    {
        if (!Native.IsWindow(hwnd) || Native.IsIconic(hwnd) || IsHung(hwnd))
            return SnapOutcome.Failed;
        Observed start = Observe(hwnd, work);
        if (Matches(start, target))
            return SnapOutcome.AlreadyInPlace;
        if (target == Slot.Full)
        {
            // One animation from any state; Win+Up from a snapped half would go to a quarter.
            Native.ShowWindow(hwnd, Native.SW_MAXIMIZE);
            WaitSettled(hwnd);
            return Native.IsZoomed(hwnd) ? SnapOutcome.Native : SnapOutcome.Failed;
        }

        var sw = Stopwatch.StartNew();
        Observed o = start;
        var pressed = new List<string>();
        var noEffect = new HashSet<(SnapState, SnapKey)>(); // retried next time, not this time
        for (int step = 0; step < SnapPlanner.MaxKeys + 2 && CanSnapNatively; step++)
        {
            IReadOnlyList<SnapKey>? plan = SnapPlanner.Plan(o.State, SnapStates.Of(target), Table, noEffect);
            if (plan is null || plan.Count == 0)
                break;
            SnapKey key = plan[0];
            if (!SendWinArrow(hwnd, key))
                break;
            Observed after = WaitTransition(hwnd, o, work);
            pressed.Add($"{key}->{after}");
            if (after.State == o.State)
                noEffect.Add((o.State, key));
            if (o.Reliable && after.Reliable && Table.Learn(o.State, key, after.State))
            {
                TableChanged = true;
                Log.Info($"snap: learned {o.State} + Win+{key} = {after.State}");
            }
            if (after.State == SnapState.Minimized)
            {
                // Should not happen (minimize is never planned); undo it, then try another way.
                Native.ShowWindow(hwnd, Native.SW_SHOWNOACTIVATE);
                WaitSettled(hwnd);
                after = Observe(hwnd, work);
            }
            o = after;
            if (Matches(o, target))
            {
                Log.Debug($"snap {Hex(hwnd)} {start} -> {target}: {string.Join(", ", pressed)} ({sw.ElapsedMilliseconds} ms)");
                return SnapOutcome.Native;
            }
        }

        Log.Info($"snap {Hex(hwnd)} {start} -> {target}: no native path (tried: {string.Join(", ", pressed)}), placing directly");
        return PlaceByRect(hwnd, target, work) ? SnapOutcome.Fallback : SnapOutcome.Failed;
    }

    /// <summary>
    /// Direct placement without maximizing first. A maximized window is restored straight into the
    /// target rectangle via its restore placement, so there is a single transition.
    /// </summary>
    public static bool PlaceByRect(nint hwnd, Slot slot, Rect work)
    {
        if (slot == Slot.Full)
        {
            Native.ShowWindow(hwnd, Native.SW_MAXIMIZE);
            return true;
        }
        Rect target = Layout.RectOf(slot, work);
        (int dl, int dt, int dr, int db) = BorderInsets(hwnd);
        int x = target.Left - dl, y = target.Top - dt;
        int w = target.Width + dl + dr, h = target.Height + dt + db;

        if (Native.IsZoomed(hwnd))
        {
            var wp = new Native.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
            if (Native.GetWindowPlacement(hwnd, ref wp))
            {
                // rcNormalPosition is in workspace coordinates (relative to the work area).
                wp.rcNormalPosition = new Native.RECT { Left = x - work.Left, Top = y - work.Top, Right = x - work.Left + w, Bottom = y - work.Top + h };
                wp.showCmd = Native.SW_SHOWNOACTIVATE;
                Native.SetWindowPlacement(hwnd, ref wp);
            }
        }
        return Native.SetWindowPos(hwnd, 0, x, y, w, h,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS);
    }

    /// <summary>Invisible resize borders: outer window rect minus the visible DWM frame.</summary>
    private static (int L, int T, int R, int B) BorderInsets(nint hwnd)
    {
        Native.GetWindowRect(hwnd, out Native.RECT outer);
        Rect frame = Frame(hwnd);
        if (Native.IsZoomed(hwnd))
            return (7, 0, 7, 7); // maximized frames are clipped; use the standard Win11 border
        return (frame.Left - outer.Left, frame.Top - outer.Top, outer.Right - frame.Right, outer.Bottom - frame.Bottom);
    }

    /// <summary>True if the window's thread does not respond; such windows are never touched.</summary>
    public static bool IsHung(nint hwnd) =>
        Native.IsHungAppWindow(hwnd)
        || Native.SendMessageTimeout(hwnd, Native.WM_NULL, 0, 0, Native.SMTO_ABORTIFHUNG, 200, out _) == 0;

    /// <summary>Makes hwnd the foreground window; works around the foreground lock.</summary>
    public static bool ForceForeground(nint hwnd)
    {
        if (Native.GetForegroundWindow() == hwnd)
            return true;
        if (IsHung(hwnd))
            return false;
        nint fg = Native.GetForegroundWindow();
        uint fgThread = fg != 0 && !IsHung(fg) ? Native.GetWindowThreadProcessId(fg, out _) : 0;
        uint self = Native.GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != self && Native.AttachThreadInput(self, fgThread, true);
        try
        {
            Native.BringWindowToTop(hwnd);
            Native.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached)
                Native.AttachThreadInput(self, fgThread, false);
        }
        if (Native.GetForegroundWindow() == hwnd)
            return true;

        // An injected key makes this process the last input source, which unlocks SetForegroundWindow.
        // Use an unassigned key: a lone Alt would open the menu bar of the previous window.
        SendKeys([Key(Native.VK_NONAME_SAFE, down: true), Key(Native.VK_NONAME_SAFE, down: false)]);
        Native.SetForegroundWindow(hwnd);
        for (int i = 0; i < 10 && Native.GetForegroundWindow() != hwnd; i++)
            Thread.Sleep(15);
        return Native.GetForegroundWindow() == hwnd;
    }

    /// <summary>Waits until a newly shown window stops moving (apps often restore their own placement).</summary>
    public static void WaitReady(nint hwnd)
    {
        var sw = Stopwatch.StartNew();
        Rect last = Frame(hwnd);
        int stable = 0;
        while (sw.ElapsedMilliseconds < ReadyTimeoutMs && stable < 4)
        {
            Thread.Sleep(50);
            if (!Native.IsWindow(hwnd))
                return;
            Rect now = Frame(hwnd);
            stable = now == last ? stable + 1 : 0;
            last = now;
        }
    }

    /// <summary>Sends one Win+Arrow to hwnd (made foreground first). Used by the self-test too.</summary>
    public static bool SendWinArrow(nint hwnd, SnapKey key)
    {
        if (!WaitModifiersReleased())
        {
            Log.Warn("modifier keys held by the user; skipping native snap");
            return false;
        }
        if (!ForceForeground(hwnd))
        {
            Log.Warn($"could not make {Hex(hwnd)} foreground");
            return false;
        }
        // Re-check right before injecting: Win+Arrow always acts on whatever is foreground.
        if (Native.GetForegroundWindow() != hwnd)
            return false;
        ushort arrow = key switch
        {
            SnapKey.Left => Native.VK_LEFT,
            SnapKey.Right => Native.VK_RIGHT,
            SnapKey.Up => Native.VK_UP,
            _ => Native.VK_DOWN,
        };

        // One event at a time with real scan codes, holding Win until the window reacts.
        WindowSnapshot before = WindowSnapshot.Of(hwnd);
        bool winDown = false, arrowDown = false;
        try
        {
            winDown = SendKeys([Key(Native.VK_LWIN, down: true)]) == 1;
            if (!winDown)
                return false;
            Thread.Sleep(KeyGapMs);
            if (Native.GetForegroundWindow() != hwnd)
                return false;
            arrowDown = SendKeys([Key(arrow, down: true)]) == 1;
            if (!arrowDown)
                return false;
            Thread.Sleep(KeyGapMs);
            arrowDown = SendKeys([Key(arrow, down: false)]) != 1;

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < HoldWinMaxMs && WindowSnapshot.Of(hwnd) == before)
                Thread.Sleep(15);
            Log.Debug($"Win+{key} on {Hex(hwnd)}: window reacted after {sw.ElapsedMilliseconds} ms" +
                      (WindowSnapshot.Of(hwnd) == before ? " (no change yet)" : ""));
            Thread.Sleep(KeyGapMs);
            return true;
        }
        finally
        {
            // Never leave a key held down: the next real key press would become a Win shortcut.
            if (arrowDown)
                SendKeys([Key(arrow, down: false)]);
            if (winDown)
            {
                SendKeys([Key(Native.VK_NONAME_SAFE, down: true)]); // keeps Start from opening on Win release
                SendKeys([Key(Native.VK_NONAME_SAFE, down: false)]);
                SendKeys([Key(Native.VK_LWIN, down: false)]);
            }
        }
    }

    /// <summary>Cheap "did anything happen to the window" comparison.</summary>
    private readonly record struct WindowSnapshot(Rect Bounds, bool Zoomed, bool Iconic)
    {
        public static WindowSnapshot Of(nint hwnd) => new(Frame(hwnd), Native.IsZoomed(hwnd), Native.IsIconic(hwnd));
    }

    /// <summary>Waits for the state change caused by a key, then for the frame to stop moving.</summary>
    public Observed WaitTransition(nint hwnd, Observed before, Rect work)
    {
        var sw = Stopwatch.StartNew();
        Rect startFrame = Frame(hwnd);
        while (sw.ElapsedMilliseconds < SettleTimeoutMs)
        {
            Thread.Sleep(PollMs);
            Observed now = Observe(hwnd, work);
            if (now.State != before.State || Frame(hwnd) != startFrame)
                break;
        }
        WaitSettled(hwnd);
        return Observe(hwnd, work);
    }

    private static bool WaitModifiersReleased()
    {
        ushort[] mods = [Native.VK_SHIFT, Native.VK_CONTROL, Native.VK_MENU, Native.VK_LWIN, Native.VK_RWIN, Native.VK_LBUTTON];
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ModifierWaitMs)
        {
            if (mods.All(vk => (Native.GetAsyncKeyState(vk) & 0x8000) == 0))
                return true;
            Thread.Sleep(20);
        }
        return false;
    }

    /// <summary>Waits until the window frame stops changing (Snap animates and may resize twice).</summary>
    public static void WaitSettled(nint hwnd)
    {
        var sw = Stopwatch.StartNew();
        Rect last = Frame(hwnd);
        int stable = 0;
        while (sw.ElapsedMilliseconds < SettleTimeoutMs && stable < 3)
        {
            Thread.Sleep(PollMs);
            Rect now = Frame(hwnd);
            stable = now == last ? stable + 1 : 0;
            last = now;
        }
    }

    private static Native.INPUT Key(ushort vk, bool down)
    {
        bool extended = vk is Native.VK_LEFT or Native.VK_RIGHT or Native.VK_UP or Native.VK_DOWN
            or Native.VK_LWIN or Native.VK_RWIN;
        uint flags = (extended ? Native.KEYEVENTF_EXTENDEDKEY : 0) | (down ? 0 : Native.KEYEVENTF_KEYUP);
        ushort scan = (ushort)Native.MapVirtualKey(vk, Native.MAPVK_VK_TO_VSC); // as a real keyboard would
        return new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            u = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } },
        };
    }

    private static uint SendKeys(Native.INPUT[] inputs)
    {
        uint sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
        if (sent != inputs.Length)
            Log.Warn($"SendInput sent {sent}/{inputs.Length} (error {Marshal.GetLastWin32Error()}); " +
                     "an elevated window may be in the foreground");
        return sent;
    }

    public static string Hex(nint hwnd) => $"0x{hwnd:X}";
}

/// <summary>Whether Windows considers a window snapped ("arranged").</summary>
internal static unsafe class WindowArrangement
{
    private static readonly delegate* unmanaged<nint, int> IsWindowArrangedFn = Load();

    /// <summary>True if user32!IsWindowArranged exists; otherwise a placement heuristic is used.</summary>
    public static bool HasApi => IsWindowArrangedFn != null;

    public static bool IsArranged(nint hwnd, Rect work)
    {
        if (IsWindowArrangedFn != null)
            return IsWindowArrangedFn(hwnd) != 0;

        // Heuristic: a snapped window is not where its restore placement says it is.
        var wp = new Native.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(hwnd, ref wp) || !Native.GetWindowRect(hwnd, out Native.RECT r))
            return false;
        Native.RECT n = wp.rcNormalPosition;
        int dx = work.Left, dy = work.Top; // workspace → screen
        return Math.Abs(n.Left + dx - r.Left) > 2 || Math.Abs(n.Top + dy - r.Top) > 2
            || Math.Abs(n.Right + dx - r.Right) > 2 || Math.Abs(n.Bottom + dy - r.Bottom) > 2;
    }

    private static delegate* unmanaged<nint, int> Load()
    {
        if (NativeLibrary.TryLoad("user32.dll", out nint lib)
            && NativeLibrary.TryGetExport(lib, "IsWindowArranged", out nint p))
            return (delegate* unmanaged<nint, int>)p;
        return null;
    }
}
