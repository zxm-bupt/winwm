using WinWM.Core;

namespace WinWM.Core.Tests;

public class OwnEventWindowTests
{
    [Fact]
    public void OperationsThatDidNothingNeverSuppressUserEvents()
    {
        var w = new OwnEventWindow(400);
        // A desktop poll every 250 ms that does nothing (the 0.2.0 bug: focus changes were ignored).
        for (uint t = 1000; t < 5000; t += 250)
        {
            w.Begin(t);
            w.End(t + 1, acted: false);
        }
        Assert.False(w.IsOwn(4100));
        Assert.False(w.IsOwn(4990));
    }

    [Fact]
    public void EventsDuringAndShortlyAfterAnActionAreOwn()
    {
        var w = new OwnEventWindow(400);
        w.Begin(1000);
        Assert.True(w.IsOwn(1000));
        Assert.True(w.Busy);
        w.End(2000, acted: true);
        Assert.True(w.IsOwn(1500));   // generated mid-operation, delivered later
        Assert.True(w.IsOwn(2399));   // late echo of our own move
        Assert.False(w.IsOwn(2401));  // user again
        Assert.False(w.IsOwn(999));   // user click from before we started
    }

    [Fact]
    public void LaterIdleOperationKeepsTheLastActionWindow()
    {
        var w = new OwnEventWindow(400);
        w.Begin(1000);
        w.End(1200, acted: true);
        w.Begin(1300);                // idle poll
        w.End(1301, acted: false);
        Assert.True(w.IsOwn(1100));
        Assert.False(w.IsOwn(1700));
    }

    [Fact]
    public void NestedOperationsCountAsOne()
    {
        var w = new OwnEventWindow(400);
        w.Begin(1000);
        w.Begin(1100);
        w.End(1200, acted: true);     // inner end does not close the window
        Assert.True(w.Busy);
        w.End(1300, acted: true);
        Assert.True(w.IsOwn(1050));
        Assert.True(w.IsOwn(1650));
    }

    [Fact]
    public void WrapsAroundTickCount()
    {
        var w = new OwnEventWindow(400);
        uint start = uint.MaxValue - 100;
        w.Begin(start);
        w.End(start + 200, acted: true); // wraps past zero
        Assert.True(w.IsOwn(start + 50));
        Assert.True(w.IsOwn(start + 550));
        Assert.False(w.IsOwn(start + 700));
        Assert.False(w.IsOwn(start - 10));
    }

    [Fact]
    public void NothingIsOwnBeforeAnyAction() =>
        Assert.False(new OwnEventWindow(400).IsOwn(0));
}
