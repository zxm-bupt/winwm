namespace WinWM.Core;

/// <summary>
/// Operations the tiling state machine needs from the OS. Desktop indices are 0-based.
/// The Windows implementation lives in WinWM.App; tests use a fake.
/// </summary>
public interface IDesktopBackend
{
    int CurrentDesktop { get; }
    int DesktopCount { get; }
    nint Foreground { get; }

    /// <summary>Desktop the window is on, or -1 if unknown / gone.</summary>
    int WindowDesktop(nint hwnd);

    /// <summary>Creates desktops at the end until there are at least <paramref name="count"/>.</summary>
    bool EnsureDesktopCount(int count);

    /// <summary>Removes desktop <paramref name="index"/>; leftover windows go to <paramref name="fallback"/>.</summary>
    bool RemoveDesktop(int index, int fallback);

    bool MoveWindow(nint hwnd, int desktop);

    /// <summary>Switches to a desktop and waits until the switch has completed.</summary>
    void SwitchTo(int desktop);

    /// <summary>True if the window still exists, is visible and is not minimized.</summary>
    bool IsPullable(nint hwnd);

    /// <summary>
    /// Number of Snap animations needed to bring the window from where it is now into
    /// <paramref name="target"/> (0 = already there). Used to pick the cheapest slot assignment.
    /// </summary>
    int SnapCost(nint hwnd, Slot target);

    /// <summary>
    /// Snaps windows[i] into slots[i] (current desktop only), then focuses <paramref name="focus"/>
    /// (0 = restore the previous foreground window).
    /// </summary>
    void ApplyLayout(IReadOnlyList<nint> windows, IReadOnlyList<Slot> slots, nint focus);

    /// <summary>Brings a window to the foreground.</summary>
    void Focus(nint hwnd);

    /// <summary>
    /// Executes a <see cref="Choreography"/>: moves windows through the given slots in order.
    /// Returns false without moving anything if before[i] is not currently in slots[i] (the caller
    /// then falls back to <see cref="ApplyLayout"/>), or false after a failed step. Afterwards
    /// <paramref name="focus"/> is focused (0 = restore the previous foreground window).
    /// </summary>
    bool ApplySteps(IReadOnlyList<nint> before, IReadOnlyList<Slot> slots,
        IReadOnlyList<(nint Hwnd, Slot Slot)> steps, nint focus);
}
