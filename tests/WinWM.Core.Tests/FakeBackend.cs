using WinWM.Core;

namespace WinWM.Core.Tests;

/// <summary>In-memory stand-in for virtual desktops + native Snap.</summary>
internal sealed class FakeBackend : IDesktopBackend
{
    public int Count = 1;
    public int Current;
    public readonly Dictionary<nint, int> WindowDesk = [];
    public readonly HashSet<nint> Unpullable = [];
    public readonly HashSet<nint> Unmovable = [];

    /// <summary>Last layout applied per desktop, as the list of windows in slot order.</summary>
    public readonly Dictionary<int, nint[]> Applied = [];
    public int LayoutCalls;
    public nint FocusedWindow;

    public int CurrentDesktop => Current;
    public int DesktopCount => Count;
    public nint Foreground => FocusedWindow;

    public int WindowDesktop(nint hwnd) => WindowDesk.TryGetValue(hwnd, out int d) ? d : -1;

    public bool EnsureDesktopCount(int count)
    {
        Count = Math.Max(Count, count);
        return true;
    }

    public bool RemoveDesktop(int index, int fallback)
    {
        foreach (nint h in WindowDesk.Keys.ToList())
        {
            if (WindowDesk[h] == index) WindowDesk[h] = fallback;
            else if (WindowDesk[h] > index) WindowDesk[h]--;
        }
        if (Current == index) Current = fallback;
        else if (Current > index) Current--;
        Count--;
        return true;
    }

    public bool MoveWindow(nint hwnd, int desktop)
    {
        if (Unmovable.Contains(hwnd) || desktop >= Count) return false;
        WindowDesk[hwnd] = desktop;
        return true;
    }

    public void SwitchTo(int desktop) => Current = desktop;

    public bool IsPullable(nint hwnd) => !Unpullable.Contains(hwnd);

    /// <summary>Slot each window was last snapped into (absent = new, floating window).</summary>
    public readonly Dictionary<nint, Slot> SlotOf = [];

    /// <summary>Rough Win11 costs: same slot 0, new window 1, half→own quarter or Full→half 1, else 2.</summary>
    public int SnapCost(nint hwnd, Slot target)
    {
        if (!SlotOf.TryGetValue(hwnd, out Slot s))
            return 1;
        if (s == target)
            return 0;
        bool oneStep = Layout.HalfOf(target) == s || (s == Slot.Full && target is Slot.LeftHalf or Slot.RightHalf);
        return oneStep ? 1 : 2;
    }

    public readonly List<(nint Hwnd, Slot Slot)> StepsApplied = [];
    public bool StepsSupported = true;

    public bool ApplySteps(IReadOnlyList<nint> before, IReadOnlyList<Slot> beforeSlots,
        IReadOnlyList<(nint Hwnd, Slot Slot)> steps, nint focus)
    {
        List<Slot> slots = [.. beforeSlots];
        if (!StepsSupported)
            return false;
        for (int i = 0; i < before.Count; i++)
            if (!SlotOf.TryGetValue(before[i], out Slot s) || s != slots[i])
                return false;
        foreach ((nint h, Slot s) in steps)
        {
            SlotOf[h] = s;
            StepsApplied.Add((h, s));
        }
        // Final order: whichever layout variant contains all the final slots.
        nint[] all = [.. before.Concat(steps.Select(st => st.Hwnd)).Distinct()];
        List<Slot> final = new[] { false, true }
            .Select(m => Layout.SlotsFor(all.Length, m).ToList())
            .First(v => all.All(h => v.Contains(SlotOf[h])));
        Applied[Current] = [.. all.OrderBy(h => final.IndexOf(SlotOf[h]))];
        LayoutCalls++;
        if (focus != 0) FocusedWindow = focus;
        return true;
    }

    public void Focus(nint hwnd) => FocusedWindow = hwnd;

    public void ApplyLayout(IReadOnlyList<nint> windows, IReadOnlyList<Slot> slots, nint focus)
    {
        foreach (nint h in windows)
            Assert.Equal(Current, WindowDesk[h]); // native Snap only works on the current desktop
        Assert.Equal(windows.Count, slots.Count);
        for (int i = 0; i < windows.Count; i++)
            SlotOf[windows[i]] = slots[i];
        Applied[Current] = [.. windows];
        LayoutCalls++;
        if (focus != 0) FocusedWindow = focus;
    }
}
