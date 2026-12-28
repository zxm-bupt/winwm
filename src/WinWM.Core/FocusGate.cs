namespace WinWM.Core;

/// <summary>
/// Decides whether a foreground change on a managed window is deliberate (which may rearrange the
/// 3-window layout) or a side effect of something else. Closing a window makes Windows activate a
/// neighbour; that focus change often arrives before the window's HIDE/DESTROY and must not be
/// mistaken for a click. Deliberate changes are a mouse click on the window or a switch through a
/// shell switcher (Alt+Tab, Win+Tab / Task View).
/// </summary>
public static class FocusGate
{
    /// <summary>
    /// Returns null to act on the focus change, otherwise the reason to ignore it.
    /// </summary>
    /// <param name="clicked">The pointer is inside the window, not over a title-bar button.</param>
    /// <param name="switcher">Alt+Tab just ended, or the previous foreground window was Task View.</param>
    /// <param name="stillForeground">The window is still the foreground window when handled.</param>
    /// <param name="removalPending">A hide/destroy/minimize of a managed window is queued.</param>
    /// <param name="closingOnDesktop">Another window on the same desktop is already hidden, gone or minimized.</param>
    public static string? SkipReason(bool clicked, bool switcher, bool stillForeground, bool removalPending,
        bool closingOnDesktop)
    {
        if (!clicked && !switcher)
            return "not a click or window switcher";
        if (!stillForeground)
            return "focus moved on";
        if (removalPending)
            return "a window is closing";
        if (closingOnDesktop)
            return "another window on this desktop is closing";
        return null;
    }
}
