using WinWM.Core;

namespace WinWM.Core.Tests;

public class LayoutTests
{
    private static readonly Rect Work = new(0, 0, 2560, 1392);

    [Theory]
    [InlineData(1, new[] { Slot.Full })]
    [InlineData(2, new[] { Slot.LeftHalf, Slot.RightHalf })]
    [InlineData(3, new[] { Slot.LeftHalf, Slot.TopRight, Slot.BottomRight })]
    [InlineData(4, new[] { Slot.TopLeft, Slot.TopRight, Slot.BottomLeft, Slot.BottomRight })]
    public void SlotsMatchRequestedLayouts(int count, Slot[] expected) =>
        Assert.Equal(expected, Layout.SlotsFor(count));

    [Fact]
    public void ClassifyRoundTripsEverySlot()
    {
        foreach (Slot slot in Enum.GetValues<Slot>())
            Assert.Equal(slot, Layout.Classify(Layout.RectOf(slot, Work), Work));
    }

    [Fact]
    public void ClassifyToleratesSmallSnapDifferences()
    {
        Rect r = Layout.RectOf(Slot.TopRight, Work);
        Rect nudged = new(r.Left + 3, r.Top - 2, r.Right + 4, r.Bottom + 1);
        Assert.Equal(Slot.TopRight, Layout.Classify(nudged, Work));
    }

    [Fact]
    public void ClassifyReturnsNullForFreeWindow() =>
        Assert.Null(Layout.Classify(new Rect(300, 200, 1500, 1000), Work));

    [Theory]
    [InlineData(0, 0, 1536, 1392, Slot.LeftHalf)]      // left half widened via the shared border
    [InlineData(1536, 0, 2560, 1392, Slot.RightHalf)]  // its narrowed neighbour
    [InlineData(1536, 0, 2560, 500, Slot.TopRight)]    // quarter resized both ways
    [InlineData(0, 900, 1100, 1392, Slot.BottomLeft)]
    public void ResizedSnappedWindowsKeepTheirSlot(int l, int t, int r, int b, Slot expected) =>
        Assert.Equal(expected, Layout.Classify(new Rect(l, t, r, b), Work));

    [Fact]
    public void SmallWindowInCornerIsNotASlot() =>
        Assert.Null(Layout.Classify(new Rect(0, 0, 200, 150), Work));

    [Fact]
    public void WorkAreaWithOffsetIsHandled()
    {
        Rect work = new(0, 48, 1920, 1080); // top taskbar
        Assert.Equal(new Rect(960, 564, 1920, 1080), Layout.RectOf(Slot.BottomRight, work));
    }
}
