using WinWM.Core;

namespace WinWM.Core.Tests;

public class FocusGateTests
{
    [Fact]
    public void ClickOnTheWindowIsAccepted() =>
        Assert.Null(FocusGate.SkipReason(clicked: true, switcher: false, stillForeground: true, removalPending: false, closingOnDesktop: false));

    [Fact]
    public void FocusChangeWithoutAClickIsIgnored()
    {
        // Closing a window activates a neighbour without any click on it; so does Alt+Tab.
        Assert.NotNull(FocusGate.SkipReason(clicked: false, switcher: false, stillForeground: true, removalPending: false, closingOnDesktop: false));
        Assert.NotNull(FocusGate.SkipReason(clicked: false, switcher: false, stillForeground: true, removalPending: false, closingOnDesktop: true));
    }

    [Fact]
    public void ClickIsDroppedWhileAWindowIsClosing() =>
        Assert.NotNull(FocusGate.SkipReason(clicked: true, switcher: false, stillForeground: true, removalPending: true, closingOnDesktop: false));

    [Fact]
    public void ClickIsDroppedWhenFocusAlreadyMovedOn() =>
        Assert.NotNull(FocusGate.SkipReason(clicked: true, switcher: false, stillForeground: false, removalPending: false, closingOnDesktop: false));

    [Fact]
    public void ClickWithAClosingNeighbourIsDropped() =>
        Assert.NotNull(FocusGate.SkipReason(clicked: true, switcher: false, stillForeground: true, removalPending: false, closingOnDesktop: true));

    [Fact]
    public void AltTabSwitchIsAccepted()
    {
        Assert.Null(FocusGate.SkipReason(clicked: false, switcher: true, stillForeground: true, removalPending: false, closingOnDesktop: false));
        Assert.NotNull(FocusGate.SkipReason(clicked: false, switcher: true, stillForeground: true, removalPending: true, closingOnDesktop: false));
        Assert.NotNull(FocusGate.SkipReason(clicked: false, switcher: true, stillForeground: true, removalPending: false, closingOnDesktop: true));
        Assert.NotNull(FocusGate.SkipReason(clicked: false, switcher: true, stillForeground: false, removalPending: false, closingOnDesktop: false));
    }
}
