namespace WinWM.Core;

/// <summary>One virtual desktop as seen by the tiler.</summary>
public sealed class DesktopModel
{
    public List<nint> Windows { get; } = [];

    /// <summary>Layout is out of date; applied when the user switches to this desktop.</summary>
    public bool Dirty { get; set; }

    /// <summary>Created by the user (e.g. Win+Ctrl+D) and still empty; kept while it is current.</summary>
    public bool UserCreated { get; set; }

    /// <summary>3-window layout with the half on the right (after a right-column window closed).</summary>
    public bool Mirrored { get; set; }

    /// <summary>
    /// A single window is normally left as it is; only when a desktop drops from 2 windows to 1
    /// is the remaining window maximized (once).
    /// </summary>
    public bool MaximizeSingle { get; set; }

    /// <summary>Slot of each window, in <see cref="Windows"/> order.</summary>
    public IReadOnlyList<Slot> Slots => Layout.SlotsFor(Windows.Count, Mirrored);
}

/// <summary>
/// Tiling rules:
/// <list type="bullet">
/// <item>New window: last desktop (new one if full), switch + focus. A lone window is not touched;
/// the 2nd takes the left half (old window right); the 3rd takes the left half, the old windows
/// move to the right column (<see cref="Choreography.Open3"/>).</item>
/// <item>2 → 1 windows: the remaining window is maximized. 3 → 2: <see cref="Choreography.Close3"/>.</item>
/// <item>Close / minimize: refill from the last non-empty desktop after it; empty desktops removed.</item>
/// <item>3 windows: the focused quarter grows into the half of its own column; the old half
/// shrinks into the quarter next to it and the third window moves across (3 single-key moves).</item>
/// <item>4 → 3 windows (nothing to refill from): the closed window's column-mate grows into that
/// column's half; the other column is untouched, so the half may be on the right.</item>
/// <item>Manual Snap (Win+Arrow / drag): the window keeps the slot it was moved to. Resizing within
/// the same slot (dragging the border between snapped windows) is left alone.</item>
/// <item>Slots other than the primary one are assigned so that the fewest Snap animations run.</item>
/// <item>Only the current desktop is laid out (native Snap needs a foreground window); others are marked dirty.</item>
/// </list>
/// Not thread-safe: call from a single thread.
/// </summary>
public sealed class TilingState(IDesktopBackend backend)
{
    private readonly List<DesktopModel> _desktops = [new()];
    private readonly Dictionary<nint, int> _owner = [];

    public IReadOnlyList<DesktopModel> Desktops => _desktops;
    public int ManagedCount => _owner.Count;
    public bool IsManaged(nint hwnd) => _owner.ContainsKey(hwnd);
    public int DesktopOf(nint hwnd) => _owner.TryGetValue(hwnd, out int d) ? d : -1;

    /// <summary>Window count per desktop for the taskbar indicator (sized to the real desktop count).</summary>
    public DesktopSnapshot Snapshot(int desktopCount, int current, bool paused)
    {
        int n = Math.Max(desktopCount, 1);
        var counts = new int[n];
        for (int i = 0; i < n && i < _desktops.Count; i++)
            counts[i] = _desktops[i].Windows.Count;
        return new DesktopSnapshot(counts, Math.Clamp(current, 0, n - 1), paused);
    }

    /// <summary>Starts tiling a new window. Returns false if it could not be placed.</summary>
    public bool Add(nint hwnd)
    {
        if (_owner.ContainsKey(hwnd))
            return false;
        int last = _desktops.Count - 1;
        bool needNew = _desktops[last].Windows.Count >= Layout.MaxPerDesktop;
        int target = needNew ? last + 1 : last;
        if (!backend.EnsureDesktopCount(target + 1) || !backend.MoveWindow(hwnd, target))
            return false;
        if (needNew)
            _desktops.Add(new DesktopModel());

        DesktopModel desk = _desktops[target];
        nint[] before = [.. desk.Windows];
        IReadOnlyList<Slot> slotsBefore = desk.Slots;
        bool wasLaidOut = !desk.Dirty;
        desk.Windows.Insert(0, hwnd);
        desk.UserCreated = false;
        desk.Mirrored = false;
        desk.MaximizeSingle = false;
        _owner[hwnd] = target;

        if (backend.CurrentDesktop != target)
            backend.SwitchTo(target);
        switch (desk.Windows.Count)
        {
            case 1:
                desk.Dirty = false;
                backend.Focus(hwnd); // a lone window stays as the app placed it
                break;
            case 2:
                LayoutNow(target, hwnd, promoteFocus: false, reorder: false); // new left, old right
                break;
            case 3 when wasLaidOut:
                RunPlan(target, before, slotsBefore, Choreography.Open3(before[0], before[1], hwnd), hwnd);
                break;
            case 3:
                // Same result as Open3: the new window (already first) takes the left half.
                LayoutNow(target, hwnd, promoteFocus: false, reorder: false);
                break;
            default:
                LayoutNow(target, hwnd, promoteFocus: false);
                break;
        }
        RemoveEmptyDesktops();
        return true;
    }

    /// <summary>
    /// Applies a choreography on the current desktop, or just records the result for a background one.
    /// Falls back to a normal layout if the windows are not where the choreography expects them.
    /// </summary>
    private void RunPlan(int d, IReadOnlyList<nint> before, IReadOnlyList<Slot> slotsBefore,
        Choreography.Plan plan, nint focus)
    {
        DesktopModel desk = _desktops[d];
        desk.Windows.Clear();
        desk.Windows.AddRange(plan.Order);
        desk.Mirrored = plan.Mirrored;
        if (d != backend.CurrentDesktop)
        {
            desk.Dirty = true;
            return;
        }
        desk.Dirty = false;
        if (!backend.ApplySteps(before, slotsBefore, plan.Steps, focus))
            backend.ApplyLayout([.. desk.Windows], desk.Slots, focus);
    }

    /// <summary>Stops tiling a window (closed, minimized or hidden) and refills its slot.</summary>
    public void Remove(nint hwnd)
    {
        if (!_owner.Remove(hwnd, out int d))
            return;
        DesktopModel desk = _desktops[d];
        IReadOnlyList<Slot> slotsBefore = desk.Slots;
        int index = desk.Windows.IndexOf(hwnd);
        desk.Windows.Remove(hwnd);

        int src = LastNonEmptyAfter(d);
        if (src >= 0)
        {
            List<nint> from = _desktops[src].Windows;
            for (int j = from.Count - 1; j >= 0; j--)
            {
                nint candidate = from[j];
                if (!backend.IsPullable(candidate) || !backend.MoveWindow(candidate, d))
                    continue;
                from.RemoveAt(j);
                _desktops[d].Windows.Add(candidate);
                _owner[candidate] = d;
                if (from.Count == 1)
                    _desktops[src].MaximizeSingle = true; // that desktop went from 2 windows to 1
                LayoutOrMarkDirty(src);
                break;
            }
        }
        if (desk.Windows.Count == 2 && slotsBefore.Count == 3 && index >= 0 && !desk.Dirty)
        {
            nint[] full = [.. desk.Windows];
            nint[] withClosed = [.. full[..index], hwnd, .. full[index..]];
            Choreography.Plan plan = Choreography.Close3(withClosed, desk.Mirrored, index);
            IReadOnlyList<Slot> remainingSlots = [.. slotsBefore.Where((_, i) => i != index)];
            RunPlan(d, full, remainingSlots, plan, 0);
        }
        else if (desk.Windows.Count == 1 && slotsBefore.Count == 2)
        {
            desk.MaximizeSingle = true;
            LayoutOrMarkDirty(d);
        }
        else if (desk.Windows.Count == 3 && slotsBefore.Count == 4 && index >= 0
            && CollapseColumn(desk, slotsBefore, slotsBefore[index]) is nint grown)
        {
            // Only the column-mate moves (one Win+Up/Down); it becomes the focused half.
            if (d == backend.CurrentDesktop)
                LayoutNow(d, grown, promoteFocus: false, reorder: false);
            else
                desk.Dirty = true;
        }
        else
        {
            LayoutOrMarkDirty(d);
        }
        RemoveEmptyDesktops();
        LayoutCurrentIfDirty();
    }

    /// <summary>
    /// Reorders the 3 remaining windows of a former 4-window desktop so that the closed window's
    /// column-mate takes that column's half and the other column stays as it is.
    /// Returns the window that grows, or null if the layout was not the 2×2 grid it expects.
    /// </summary>
    private static nint? CollapseColumn(DesktopModel desk, IReadOnlyList<Slot> slotsBefore, Slot removed)
    {
        if (Layout.ColumnMate(removed) is not Slot mateSlot)
            return null;
        // Where each remaining window was (slotsBefore still includes the removed slot).
        var at = new Dictionary<Slot, nint>();
        int k = 0;
        foreach (Slot s in slotsBefore)
            if (s != removed)
                at[s] = desk.Windows[k++];
        bool left = removed is Slot.TopLeft or Slot.BottomLeft;
        desk.Mirrored = !left;
        IReadOnlyList<Slot> slots = desk.Slots; // [half, other column clockwise]
        nint grown = at[mateSlot];
        desk.Windows.Clear();
        desk.Windows.Add(grown);
        desk.Windows.Add(at[slots[1]]);
        desk.Windows.Add(at[slots[2]]);
        return grown;
    }

    /// <summary>Foreground changed. Returns true if the model is out of sync and needs a rebuild.</summary>
    public bool OnFocus(nint hwnd)
    {
        if (!_owner.TryGetValue(hwnd, out int d))
            return false;
        int actual = backend.WindowDesktop(hwnd);
        if (actual >= 0 && actual != d)
            return true;
        if (_desktops[d].Windows.Count == 3 && _desktops[d].Windows[0] != hwnd && d == backend.CurrentDesktop)
            LayoutNow(d, hwnd, promoteFocus: true);
        return false;
    }

    /// <summary>
    /// The user moved a window with native Snap or by dragging. <paramref name="slot"/> is where it
    /// landed (null = free-floating). Maximized windows are left alone until the next relayout.
    /// </summary>
    public void OnManualPlacement(nint hwnd, Slot? slot, bool maximized)
    {
        if (maximized || !_owner.TryGetValue(hwnd, out int d) || d != backend.CurrentDesktop)
            return;
        List<nint> list = _desktops[d].Windows;
        if (list.Count == 1)
            return; // a lone window may be placed anywhere
        int from = list.IndexOf(hwnd);
        int to = slot is { } s ? IndexOfSlot(_desktops[d].Slots, s) : -1;
        if (to == from)
            return; // still in its own slot, e.g. resized via the shared border: keep the user's size
        if (to >= 0)
            (list[from], list[to]) = (list[to], list[from]);
        // Snaps the displaced window into the vacated slot, or a free-floating window back.
        // No reordering: the user chose this arrangement.
        LayoutNow(d, hwnd, promoteFocus: false, reorder: false);
    }

    /// <summary>Call when the current desktop or the desktop count may have changed externally.</summary>
    /// <returns>True if desktops were removed externally and a rebuild is needed.</returns>
    public bool OnDesktopsChanged()
    {
        int count = backend.DesktopCount;
        if (count < _desktops.Count)
            return true;
        while (_desktops.Count < count)
            _desktops.Add(new DesktopModel { UserCreated = true });

        LayoutCurrentIfDirty();
        RemoveEmptyDesktops();
        return false;
    }

    /// <summary>
    /// Re-packs all <paramref name="windows"/> (given per desktop, in z-order) into groups of
    /// <see cref="Layout.MaxPerDesktop"/> and lays out the current desktop.
    /// </summary>
    public void Rebuild(IEnumerable<(nint Hwnd, int Desktop)> windows)
    {
        int current = Math.Max(0, backend.CurrentDesktop);
        _desktops.Clear();
        _desktops.Add(new DesktopModel());
        _owner.Clear();

        int placed = 0;
        foreach ((nint hwnd, _) in windows.OrderBy(w => w.Desktop)) // stable: keeps z-order
        {
            int target = placed / Layout.MaxPerDesktop;
            if (!backend.EnsureDesktopCount(target + 1) || !backend.MoveWindow(hwnd, target))
                continue;
            while (_desktops.Count <= target)
                _desktops.Add(new DesktopModel());
            _desktops[target].Windows.Add(hwnd);
            _owner[hwnd] = target;
            placed++;
        }
        foreach (DesktopModel desk in _desktops)
            desk.Dirty = desk.Windows.Count > 0;

        for (int i = backend.DesktopCount - 1; i >= _desktops.Count; i--)
            backend.RemoveDesktop(i, i - 1);
        int goTo = Math.Min(current, _desktops.Count - 1);
        if (backend.CurrentDesktop != goTo)
            backend.SwitchTo(goTo);
        LayoutNow(goTo, 0, promoteFocus: true);
    }

    private void LayoutOrMarkDirty(int d)
    {
        if (d == backend.CurrentDesktop)
            LayoutNow(d, 0, promoteFocus: true);
        else
            _desktops[d].Dirty = true;
    }

    private void LayoutCurrentIfDirty()
    {
        int cur = backend.CurrentDesktop;
        if (cur >= 0 && cur < _desktops.Count && _desktops[cur].Dirty)
            LayoutNow(cur, 0, promoteFocus: true);
    }

    /// <param name="focus">Window to focus afterwards; 0 = keep the current foreground.</param>
    /// <param name="promoteFocus">With 3 windows, move the focused window into a half slot.</param>
    /// <param name="reorder">Assign the free slots so that the fewest Snap animations run.</param>
    private void LayoutNow(int d, nint focus, bool promoteFocus, bool reorder = true)
    {
        DesktopModel desk = _desktops[d];
        List<nint> list = desk.Windows;
        if (list.Count == 1)
        {
            desk.Dirty = false;
            if (desk.MaximizeSingle)
            {
                desk.MaximizeSingle = false;
                backend.ApplyLayout([.. list], [Slot.Full], focus);
            }
            return;
        }
        IReadOnlyList<(nint, Slot)>? steps = null;
        nint[] before = [.. list];
        IReadOnlyList<Slot> slotsBefore = desk.Slots;
        if (promoteFocus && list.Count == 3)
        {
            nint f = focus != 0 ? focus : backend.Foreground;
            if (Choreography.Focus3(before, desk.Mirrored, list.IndexOf(f)) is { } plan)
            {
                steps = plan.Steps;
                desk.Mirrored = plan.Mirrored;
                list.Clear();
                list.AddRange(plan.Order);
                reorder = false; // the user expects exactly this arrangement
            }
        }
        // With 3 windows slot 0 is the half-screen slot and is reserved for the new/focused window.
        IReadOnlyList<Slot> slots = desk.Slots;
        if (reorder)
            AssignCheapest(list, slots, fixedCount: list.Count == 3 ? 1 : 0);
        desk.Dirty = false;
        if (list.Count == 0)
            return;
        if (steps is { Count: > 0 } && backend.ApplySteps(before, slotsBefore, steps, focus))
            return;
        backend.ApplyLayout([.. list], slots, focus);
    }

    /// <summary>
    /// Reorders list[fixedCount..] so that the total number of Snap animations is minimal. Tries
    /// every permutation (at most 4! = 24); ties keep the earliest, so the current order wins.
    /// </summary>
    private void AssignCheapest(List<nint> list, IReadOnlyList<Slot> slots, int fixedCount)
    {
        int n = list.Count;
        if (n - fixedCount < 2)
            return;
        var cost = new int[n, n];
        for (int w = 0; w < n; w++)
            for (int s = 0; s < n; s++)
                cost[w, s] = backend.SnapCost(list[w], slots[s]);

        int[] perm = [.. Enumerable.Range(0, n)]; // perm[slot] = window index
        int[] best = [.. perm];
        int bestCost = Total(perm);
        while (NextPermutation(perm, fixedCount))
        {
            int c = Total(perm);
            if (c < bestCost)
            {
                bestCost = c;
                best = [.. perm];
            }
        }
        nint[] snapshot = [.. list];
        for (int s = 0; s < n; s++)
            list[s] = snapshot[best[s]];

        int Total(int[] p)
        {
            int sum = 0;
            for (int s = 0; s < n; s++)
                sum += cost[p[s], s];
            return sum;
        }
    }

    /// <summary>Advances a[start..] to the next lexicographic permutation; false after the last.</summary>
    private static bool NextPermutation(int[] a, int start)
    {
        int i = a.Length - 2;
        while (i >= start && a[i] >= a[i + 1])
            i--;
        if (i < start)
            return false;
        int j = a.Length - 1;
        while (a[j] <= a[i])
            j--;
        (a[i], a[j]) = (a[j], a[i]);
        Array.Reverse(a, i + 1, a.Length - i - 1);
        return true;
    }

    private int LastNonEmptyAfter(int d)
    {
        for (int i = _desktops.Count - 1; i > d; i--)
            if (_desktops[i].Windows.Count > 0)
                return i;
        return -1;
    }

    /// <summary>Removes empty desktops (never the first, never a user-created one that is current).</summary>
    private void RemoveEmptyDesktops()
    {
        for (int i = _desktops.Count - 1; i >= 1; i--)
        {
            DesktopModel desk = _desktops[i];
            if (desk.Windows.Count > 0 || (desk.UserCreated && i == backend.CurrentDesktop))
                continue;
            int fallback = i - 1;
            if (!backend.RemoveDesktop(i, fallback))
                continue;
            _desktops.RemoveAt(i);
            foreach (nint hwnd in _owner.Keys.ToList())
                if (_owner[hwnd] > i)
                    _owner[hwnd]--;
        }
    }

    private static int IndexOfSlot(IReadOnlyList<Slot> slots, Slot slot)
    {
        for (int i = 0; i < slots.Count; i++)
            if (slots[i] == slot)
                return i;
        return -1;
    }
}
