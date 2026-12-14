using WinWM.Core;

namespace WinWM.App.Platform;

/// <summary>Real <see cref="IDesktopBackend"/>: virtual desktops + native Snap.</summary>
internal sealed class WindowsBackend(VirtualDesktops vda, SnapDriver snap, WindowFilter filter,
    Action<TransitionTable> saveTable) : IDesktopBackend
{
    public SnapDriver Driver => snap;

    /// <summary>
    /// Set whenever something was moved, focused, created or switched. The engine uses it to tell
    /// our own window events from the user's; it resets the flag at the start of each operation.
    /// </summary>
    public bool Acted { get; set; }

    public int CurrentDesktop => vda.Current;
    public int DesktopCount => vda.Count;
    public nint Foreground => Native.GetForegroundWindow();

    public int WindowDesktop(nint hwnd) => Native.IsWindow(hwnd) ? vda.WindowDesktop(hwnd) : -1;

    public bool EnsureDesktopCount(int count)
    {
        for (int attempt = 0; attempt < 3 && vda.Count < count; attempt++)
        {
            Acted = true;
            vda.Create();
        }
        bool ok = vda.Count >= count;
        if (!ok)
            Log.Error($"could not create virtual desktop #{count}");
        return ok;
    }

    public bool RemoveDesktop(int index, int fallback)
    {
        Acted = true;
        bool ok = vda.Remove(index, fallback);
        if (!ok)
            Log.Error($"could not remove virtual desktop #{index + 1}");
        return ok;
    }

    public bool MoveWindow(nint hwnd, int desktop)
    {
        if (vda.WindowDesktop(hwnd) != desktop)
            Acted = true;
        bool ok = vda.MoveWindow(hwnd, desktop);
        if (!ok)
            Log.Warn($"move {SnapDriver.Hex(hwnd)} to desktop {desktop + 1} failed");
        return ok;
    }

    public void SwitchTo(int desktop)
    {
        Acted = true;
        vda.GoTo(desktop);
        for (int i = 0; i < 40 && vda.Current != desktop; i++)
            Thread.Sleep(25);
        Thread.Sleep(120); // let Explorer finish re-activating the desktop's last window
    }

    public bool IsPullable(nint hwnd) =>
        Native.IsWindow(hwnd) && Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd);

    public int SnapCost(nint hwnd, Slot target) =>
        Native.IsWindow(hwnd) ? snap.Cost(hwnd, target, snap.WorkArea()) : 0;

    /// <summary>
    /// Plans every move first (logged as one block), then executes: windows already in place are
    /// skipped, and the window that should end up focused is moved last, so no extra activation
    /// is needed afterwards.
    /// </summary>
    public void ApplyLayout(IReadOnlyList<nint> windows, IReadOnlyList<Slot> slots, nint focus)
    {
        nint before = Native.GetForegroundWindow();
        nint focusTarget = focus != 0 ? focus : before;
        Rect work = snap.WorkArea();

        var moves = new List<(nint Hwnd, Slot Slot)>();
        var plan = new List<string>();
        for (int i = 0; i < windows.Count && i < slots.Count; i++)
        {
            nint hwnd = windows[i];
            if (!Native.IsWindow(hwnd))
                continue;
            Observed o = snap.Observe(hwnd, work);
            IReadOnlyList<SnapKey>? keys = snap.Plan(o, slots[i]);
            if (keys is { Count: 0 })
                continue;
            moves.Add((hwnd, slots[i]));
            string how = slots[i] == Slot.Full ? "maximize"
                : keys is null ? "direct" : string.Join("+", keys.Select(k => $"Win+{k}"));
            plan.Add($"{SnapDriver.Hex(hwnd)} {o} -> {slots[i]} [{how}]");
        }
        if (moves.Count == 0)
            return;
        Acted = true;
        Log.Info($"layout {windows.Count} windows, {moves.Count} to move: {string.Join("; ", plan)}");

        foreach ((nint hwnd, Slot slot) in moves.OrderBy(m => m.Hwnd == focusTarget ? 1 : 0))
            snap.MoveTo(hwnd, slot, work);

        if (snap.TableChanged)
        {
            snap.TableChanged = false;
            saveTable(snap.Table);
        }
        if (focusTarget != 0 && Native.IsWindow(focusTarget) && Native.GetForegroundWindow() != focusTarget)
            SnapDriver.ForceForeground(focusTarget);
    }

    public void Focus(nint hwnd)
    {
        if (!Native.IsWindow(hwnd) || Native.GetForegroundWindow() == hwnd)
            return;
        Acted = true;
        SnapDriver.ForceForeground(hwnd);
    }

    public bool ApplySteps(IReadOnlyList<nint> before, IReadOnlyList<Slot> slots,
        IReadOnlyList<(nint Hwnd, Slot Slot)> steps, nint focus)
    {
        if (!snap.CanSnapNatively)
            return false;
        nint previousForeground = Native.GetForegroundWindow();
        Rect work = snap.WorkArea();
        for (int i = 0; i < before.Count; i++)
        {
            nint hwnd = before[i];
            if (!Native.IsWindow(hwnd) || SnapDriver.IsHung(hwnd)
                || !SnapDriver.Matches(snap.Observe(hwnd, work), slots[i]))
            {
                Log.Info($"choreography skipped: {SnapDriver.Hex(hwnd)} is not in {slots[i]}");
                return false;
            }
        }

        Acted = true;
        Log.Info($"choreography: {string.Join("; ", steps.Select(st => $"{SnapDriver.Hex(st.Hwnd)} -> {st.Slot}"))}");
        bool ok = true;
        foreach ((nint hwnd, Slot slot) in steps)
        {
            if (!snap.TryDesignedKey(hwnd, slot, work) && snap.MoveTo(hwnd, slot, work) == SnapOutcome.Failed)
            {
                Log.Warn($"choreography step {SnapDriver.Hex(hwnd)} -> {slot} failed; relaying out");
                ok = false;
                break;
            }
        }
        if (snap.TableChanged)
        {
            snap.TableChanged = false;
            saveTable(snap.Table);
        }
        nint target = focus != 0 ? focus : previousForeground;
        if (ok && target != 0 && Native.IsWindow(target) && Native.GetForegroundWindow() != target)
            SnapDriver.ForceForeground(target);
        return ok;
    }

    /// <summary>All tileable windows on all desktops, in z-order (topmost first).</summary>
    public List<(nint Hwnd, int Desktop)> ScanWindows()
    {
        var result = new List<(nint, int)>();
        Exception? failure = null;
        Native.EnumWindows((hwnd, _) =>
        {
            // An exception must never cross back into native code: that kills the process.
            try
            {
                if (filter.IsTileable(hwnd, allowOtherDesktop: true))
                {
                    int d = vda.WindowDesktop(hwnd);
                    if (d >= 0)
                        result.Add((hwnd, d));
                }
                return true;
            }
            catch (Exception ex)
            {
                failure = ex;
                return false;
            }
        }, 0);
        if (failure is not null)
            throw new InvalidOperationException("window scan failed", failure);
        return result;
    }
}
