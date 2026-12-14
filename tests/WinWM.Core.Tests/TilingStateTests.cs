using WinWM.Core;

namespace WinWM.Core.Tests;

public class TilingStateTests
{
    private readonly FakeBackend _os = new();
    private readonly TilingState _state;

    public TilingStateTests() => _state = new TilingState(_os);

    private void Open(params int[] ids)
    {
        foreach (int id in ids)
        {
            _os.WindowDesk[id] = _os.Current;
            Assert.True(_state.Add(id));
        }
    }

    private int[] Desk(int i) => [.. _state.Desktops[i].Windows.Select(h => (int)h)];

    [Fact]
    public void FirstFourWindowsShareDesktopNewestFirst()
    {
        Open(1, 2, 3);
        Assert.Equal([3, 2, 1], Desk(0));  // new 3 left half, 2 top-right, 1 bottom-right
        Open(4);
        Assert.Single(_state.Desktops);
        Assert.Equal(4, (int)_os.FocusedWindow);
        // 2 (top-right) and 1 (bottom-right) stay put; only 3 (left half → bottom-left) and the
        // new window move: 2 animations instead of 5.
        Assert.Equal([4, 2, 3, 1], Desk(0));
        Assert.Equal(Slot.TopRight, _os.SlotOf[2]);
        Assert.Equal(Slot.BottomRight, _os.SlotOf[1]);
    }

    [Fact]
    public void ThirdWindowTakesLeftHalfAndAllThreeAreLaidOut()
    {
        Open(1, 2);                        // 2 left, 1 right
        Open(3);
        Assert.Equal(Slot.LeftHalf, _os.SlotOf[3]);
        Assert.Equal(Slot.TopRight, _os.SlotOf[2]);
        Assert.Equal(Slot.BottomRight, _os.SlotOf[1]);
        Assert.Equal([3, 2, 1], _os.Applied[0].Select(h => (int)h));
    }

    [Fact]
    public void FifthWindowCreatesAndSwitchesToNewDesktop()
    {
        Open(1, 2, 3, 4, 5);
        Assert.Equal(2, _state.Desktops.Count);
        Assert.Equal(2, _os.Count);
        Assert.Equal(1, _os.Current);
        Assert.Equal(1, _os.WindowDesk[5]);
        Assert.Equal([5], Desk(1));
        Assert.Equal(5, (int)_os.FocusedWindow);
        Assert.False(_os.SlotOf.ContainsKey(5)); // lone window is not maximized
    }

    [Fact]
    public void NineWindowsUseThreeDesktops()
    {
        Open(1, 2, 3, 4, 5, 6, 7, 8, 9);
        Assert.Equal(3, _state.Desktops.Count);
        Assert.Equal([9], Desk(2));
        Assert.Equal(9, _state.ManagedCount);
    }

    [Fact]
    public void ClosingOnFirstDesktopPullsFromLastAndRemovesEmptyDesktop()
    {
        Open(1, 2, 3, 4, 5);               // desktop 0: 4 3 2 1, desktop 1: 5 (current)
        _os.WindowDesk.Remove(2);
        _state.Remove(2);

        Assert.Single(_state.Desktops);
        Assert.Equal(1, _os.Count);
        Assert.Equal(0, _os.WindowDesk[5]);
        Assert.Equal(0, _os.Current);       // removing the current desktop falls back to 0
        // The pulled window fills the hole left by 2 (top-right); the others do not move.
        Assert.Equal([4, 5, 3, 1], Desk(0));
        Assert.Equal([4, 5, 3, 1], _os.Applied[0].Select(h => (int)h));
    }

    [Fact]
    public void PullIntoBackgroundDesktopMarksItDirtyUntilSwitchedTo()
    {
        Open(1, 2, 3, 4, 5, 6);            // desktop 1: 6 5 (current)
        int callsBefore = _os.LayoutCalls;
        _os.WindowDesk.Remove(1);
        _state.Remove(1);                  // desktop 0 is in the background

        Assert.Equal([4, 2, 3, 5], Desk(0));
        Assert.True(_state.Desktops[0].Dirty);
        Assert.Equal([6], Desk(1));
        Assert.Equal(callsBefore + 1, _os.LayoutCalls); // only desktop 1 re-laid out

        _os.Current = 0;
        Assert.False(_state.OnDesktopsChanged());
        Assert.False(_state.Desktops[0].Dirty);
        Assert.Equal([4, 2, 3, 5], _os.Applied[0].Select(h => (int)h));
    }

    [Fact]
    public void PullSkipsWindowsThatAreAlreadyMinimized()
    {
        Open(1, 2, 3, 4, 5, 6);            // desktop 1: 6 5
        _os.Unpullable.Add(5);
        _state.Remove(1);
        Assert.Equal([4, 2, 3, 6], Desk(0));
        Assert.Equal([5], Desk(1));
    }

    [Fact]
    public void ClosingLastWindowOfLastDesktopRemovesIt()
    {
        Open(1, 2, 3, 4, 5);
        _state.Remove(5);
        Assert.Single(_state.Desktops);
        Assert.Equal(1, _os.Count);
    }

    // After Open(1, 2, 3): A = 3 left half, B = 2 top-right, C = 1 bottom-right.
    private void AssertSlots(params (int Hwnd, Slot Slot)[] expected)
    {
        foreach ((int h, Slot slot) in expected)
            Assert.Equal(slot, _os.SlotOf[h]);
    }

    private void Click(int hwnd)
    {
        _os.StepsApplied.Clear();
        _os.FocusedWindow = hwnd;
        Assert.False(_state.OnFocus(hwnd));
    }

    private (int, Slot)[] Steps() => [.. _os.StepsApplied.Select(st => ((int)st.Hwnd, st.Slot))];

    [Fact]
    public void LoneWindowIsLeftAlone()
    {
        Open(1);
        Assert.Equal(0, _os.LayoutCalls);
        Assert.False(_os.SlotOf.ContainsKey(1));
        Assert.Equal(1, (int)_os.FocusedWindow);
        _state.OnManualPlacement(1, null, maximized: false); // user moves it: still left alone
        Assert.Equal(0, _os.LayoutCalls);
    }

    [Fact]
    public void SecondWindowTakesLeftHalfOldGoesRight()
    {
        Open(1, 2);
        Assert.Equal(Slot.LeftHalf, _os.SlotOf[2]);
        Assert.Equal(Slot.RightHalf, _os.SlotOf[1]);
        Assert.Equal(2, (int)_os.FocusedWindow);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void TwoToOneMaximizesTheRemainingWindow(int closed)
    {
        Open(1, 2);
        _state.Remove(closed);
        Assert.Equal(Slot.Full, _os.SlotOf[3 - closed]);
        int calls = _os.LayoutCalls;
        _state.OnManualPlacement(3 - closed, null, maximized: false); // only once
        Assert.Equal(calls, _os.LayoutCalls);
    }

    [Fact]
    public void ThirdWindowUsesOpen3Choreography()
    {
        Open(1, 2);                        // 2 left, 1 right
        _os.StepsApplied.Clear();
        Open(3);
        // Left → top-left, right → bottom-right, left → top-right, new → left half.
        Assert.Equal([(2, Slot.TopLeft), (1, Slot.BottomRight), (2, Slot.TopRight), (3, Slot.LeftHalf)], Steps());
        Assert.Equal([3, 2, 1], Desk(0));
        Assert.Equal(3, (int)_os.FocusedWindow);
    }

    // After Open(1, 2, 3): A = 3 left half, B = 2 top-right, C = 1 bottom-right.
    [Theory]
    [InlineData(2, new[] { 3, 1 }, 1, Slot.RightHalf)]   // close top-right: bottom-right grows up
    [InlineData(1, new[] { 3, 2 }, 2, Slot.RightHalf)]   // close bottom-right: top-right grows down
    public void ThreeToTwoQuarterClosedGrowsTheOtherQuarter(int closed, int[] expected, int grown, Slot half)
    {
        Open(1, 2, 3);
        _os.StepsApplied.Clear();
        _state.Remove(closed);
        Assert.Equal([(grown, half)], Steps());
        Assert.Equal(expected, Desk(0));
    }

    [Fact]
    public void ThreeToTwoHalfClosedSlidesTopAcrossThenGrowsBoth()
    {
        Open(1, 2, 3);                     // 3 left half, 2 TR, 1 BR
        _os.StepsApplied.Clear();
        _state.Remove(3);
        // Top quarter → across, bottom quarter → its half, top quarter → the other half.
        Assert.Equal([(2, Slot.TopLeft), (1, Slot.RightHalf), (2, Slot.LeftHalf)], Steps());
        Assert.Equal([2, 1], Desk(0));
    }

    [Fact]
    public void ThreeToTwoMirroredHalfClosed()
    {
        Open(1, 2, 3, 4);                  // 4 TL, 2 TR, 3 BL, 1 BR
        _state.Remove(2);                  // 1 right half, 3 BL, 4 TL
        _os.StepsApplied.Clear();
        _state.Remove(1);
        Assert.Equal([(4, Slot.TopRight), (3, Slot.LeftHalf), (4, Slot.RightHalf)], Steps());
        Assert.Equal([3, 4], Desk(0));
    }

    [Fact]
    public void ClickTopRightGrowsItToTheRightHalf()
    {
        Open(1, 2, 3);
        Click(2);                          // B
        Assert.Equal([(3, Slot.TopLeft), (1, Slot.BottomLeft), (2, Slot.RightHalf)],
            _os.StepsApplied.Select(st => ((int)st.Hwnd, st.Slot)));
        AssertSlots((2, Slot.RightHalf), (3, Slot.TopLeft), (1, Slot.BottomLeft));
        Assert.True(_state.Desktops[0].Mirrored);
        Assert.Equal(2, Desk(0)[0]);
        Assert.Equal(2, (int)_os.FocusedWindow);
    }

    [Fact]
    public void ClickBottomRightGrowsItToTheRightHalf()
    {
        Open(1, 2, 3);
        Click(1);                          // C
        Assert.Equal([(3, Slot.BottomLeft), (2, Slot.TopLeft), (1, Slot.RightHalf)],
            _os.StepsApplied.Select(st => ((int)st.Hwnd, st.Slot)));
        AssertSlots((1, Slot.RightHalf), (2, Slot.TopLeft), (3, Slot.BottomLeft));
    }

    [Fact]
    public void FromMirroredClickTopLeftGrowsItToTheLeftHalf()
    {
        Open(1, 2, 3);
        Click(1);                          // now: C=1 right, B=2 top-left, A=3 bottom-left
        Click(2);                          // the top-left window
        Assert.Equal([(1, Slot.TopRight), (3, Slot.BottomRight), (2, Slot.LeftHalf)],
            _os.StepsApplied.Select(st => ((int)st.Hwnd, st.Slot)));
        AssertSlots((2, Slot.LeftHalf), (1, Slot.TopRight), (3, Slot.BottomRight));
        Assert.False(_state.Desktops[0].Mirrored);
    }

    [Fact]
    public void FromMirroredClickBottomLeftGrowsItToTheLeftHalf()
    {
        Open(1, 2, 3);
        Click(1);                          // C=1 right, B=2 top-left, A=3 bottom-left
        Click(3);                          // the bottom-left window
        Assert.Equal([(1, Slot.BottomRight), (2, Slot.TopRight), (3, Slot.LeftHalf)],
            _os.StepsApplied.Select(st => ((int)st.Hwnd, st.Slot)));
        AssertSlots((3, Slot.LeftHalf), (2, Slot.TopRight), (1, Slot.BottomRight));
    }

    [Fact]
    public void ClickingTheHalfDoesNothing()
    {
        Open(1, 2, 3);
        int calls = _os.LayoutCalls;
        Click(3);
        Assert.Equal(calls, _os.LayoutCalls);
    }

    [Fact]
    public void Focus3FallsBackToLayoutWhenWindowsAreNotInPlace()
    {
        Open(1, 2, 3);
        _os.StepsSupported = false;        // e.g. a window was moved by hand meanwhile
        Click(2);
        Assert.Empty(_os.StepsApplied);
        AssertSlots((2, Slot.RightHalf), (3, Slot.TopLeft), (1, Slot.BottomLeft));
    }

    // Open(1, 2, 3, 4) gives 4 = top-left, 2 = top-right, 3 = bottom-left, 1 = bottom-right.
    [Theory]
    [InlineData(4, 3, Slot.LeftHalf, false)]   // close top-left → bottom-left grows to the left half
    [InlineData(3, 4, Slot.LeftHalf, false)]   // close bottom-left → top-left grows
    [InlineData(2, 1, Slot.RightHalf, true)]   // close top-right → bottom-right grows to the right half
    [InlineData(1, 2, Slot.RightHalf, true)]   // close bottom-right → top-right grows
    public void FourToThreeGrowsTheColumnMate(int closed, int mate, Slot half, bool mirrored)
    {
        Open(1, 2, 3, 4);
        var before = new Dictionary<nint, Slot>(_os.SlotOf);
        _os.FocusedWindow = 0;
        _os.WindowDesk.Remove(closed);
        _state.Remove(closed);

        Assert.Equal(mate, Desk(0)[0]);
        Assert.Equal(mirrored, _state.Desktops[0].Mirrored);
        Assert.Equal(half, _os.SlotOf[mate]);
        Assert.Equal(mate, (int)_os.FocusedWindow);
        foreach (int other in Desk(0).Where(h => h != mate))
            Assert.Equal(before[other], _os.SlotOf[other]); // the other column did not move
    }

    [Fact]
    public void FourToThreeWithRefillKeepsFourWindows()
    {
        Open(1, 2, 3, 4, 5);               // desktop 1 has a window to pull back
        _state.Remove(4);
        Assert.Equal(4, _state.Desktops[0].Windows.Count);
        Assert.False(_state.Desktops[0].Mirrored);
    }

    [Fact]
    public void AfterFourToThreeClickingAQuarterUsesFocus3()
    {
        Open(1, 2, 3, 4);                  // 4 TL, 2 TR, 3 BL, 1 BR
        _state.Remove(2);                  // → 1 right half, 3 bottom-left, 4 top-left
        _os.StepsApplied.Clear();
        Click(4);                          // top-left grows to the left half
        Assert.Equal([(1, Slot.TopRight), (3, Slot.BottomRight), (4, Slot.LeftHalf)],
            _os.StepsApplied.Select(st => ((int)st.Hwnd, st.Slot)));
    }

    [Fact]
    public void NewThirdWindowTakesTheLeftHalf()
    {
        Open(1, 2, 3, 4);
        _state.Remove(2);                  // mirrored 3
        _state.Remove(1);                  // 2 windows
        Open(5);
        Assert.False(_state.Desktops[0].Mirrored);
        Assert.Equal(Slot.LeftHalf, _os.SlotOf[5]);
    }

    [Fact]
    public void SnapshotCountsWindowsPerDesktop()
    {
        Open(1, 2, 3, 4, 5);
        DesktopSnapshot snap = _state.Snapshot(_os.Count, _os.Current, paused: false);
        Assert.Equal([4, 1], snap.WindowCounts);
        Assert.Equal(1, snap.Current);
        Assert.Equal(snap, _state.Snapshot(_os.Count, _os.Current, paused: false)); // value equality
        Assert.NotEqual(snap, _state.Snapshot(_os.Count, 0, paused: false));
    }

    [Fact]
    public void SnapshotIncludesEmptyUserCreatedDesktop()
    {
        Open(1);
        DesktopSnapshot snap = _state.Snapshot(desktopCount: 2, current: 1, paused: true);
        Assert.Equal([1, 0], snap.WindowCounts);
        Assert.True(snap.Paused);
    }

    [Fact]
    public void FocusWithTwoOrFourWindowsDoesNotRelayout()
    {
        Open(1, 2);
        int calls = _os.LayoutCalls;
        _state.OnFocus(1);
        Assert.Equal(calls, _os.LayoutCalls);
    }

    [Fact]
    public void FocusOnExternallyMovedWindowRequestsRebuild()
    {
        Open(1, 2);
        _os.WindowDesk[1] = 3;
        Assert.True(_state.OnFocus(1));
    }

    [Fact]
    public void ManualSnapSwapsSlots()
    {
        Open(1, 2);                        // 2 = left, 1 = right
        _state.OnManualPlacement(1, Slot.LeftHalf, maximized: false);
        Assert.Equal([1, 2], Desk(0));
        Assert.Equal([1, 2], _os.Applied[0].Select(h => (int)h));
        Assert.Equal(1, (int)_os.FocusedWindow);
    }

    [Fact]
    public void ManualSnapWithThreeWindowsIsNotUndoneByFocusRule()
    {
        Open(1, 2, 3);                     // 3 half, 2 TR, 1 BR
        _os.FocusedWindow = 3;
        _state.OnManualPlacement(3, Slot.BottomRight, maximized: false);
        Assert.Equal([1, 2, 3], Desk(0));
    }

    [Fact]
    public void FreeFloatingWindowIsSnappedBack()
    {
        Open(1, 2);
        int calls = _os.LayoutCalls;
        _state.OnManualPlacement(1, null, maximized: false);
        Assert.Equal([2, 1], Desk(0));
        Assert.Equal(calls + 1, _os.LayoutCalls);
    }

    [Fact]
    public void ResizingViaSharedBorderDoesNotRelayout()
    {
        Open(1, 2);                        // 2 = left, 1 = right
        int calls = _os.LayoutCalls;
        _state.OnManualPlacement(2, Slot.LeftHalf, maximized: false);
        _state.OnManualPlacement(1, Slot.RightHalf, maximized: false);
        Assert.Equal(calls, _os.LayoutCalls);
    }

    [Fact]
    public void ManualMaximizeIsLeftAlone()
    {
        Open(1, 2);
        int calls = _os.LayoutCalls;
        _state.OnManualPlacement(1, Slot.Full, maximized: true);
        Assert.Equal(calls, _os.LayoutCalls);
    }

    [Fact]
    public void UserCreatedDesktopReceivesNextWindowAndIsKeptWhileEmptyAndCurrent()
    {
        Open(1, 2);
        _os.Count = 2; _os.Current = 1;    // Win+Ctrl+D
        Assert.False(_state.OnDesktopsChanged());
        Assert.Equal(2, _state.Desktops.Count);

        Open(3);
        Assert.Equal([3], Desk(1));
        Assert.Equal(1, _os.WindowDesk[3]);
    }

    [Fact]
    public void EmptyUserCreatedDesktopIsRemovedWhenLeft()
    {
        Open(1);
        _os.Count = 2; _os.Current = 1;
        _state.OnDesktopsChanged();
        _os.Current = 0;
        _state.OnDesktopsChanged();
        Assert.Single(_state.Desktops);
        Assert.Equal(1, _os.Count);
    }

    [Fact]
    public void ExternallyRemovedDesktopRequestsRebuild()
    {
        Open(1, 2, 3, 4, 5);
        _os.Count = 1; _os.Current = 0;
        Assert.True(_state.OnDesktopsChanged());
    }

    [Fact]
    public void RebuildRepacksAcrossDesktopsAndRemovesExtras()
    {
        _os.Count = 3;
        (nint, int)[] windows = [(1, 0), (2, 0), (3, 1), (4, 1), (5, 1), (6, 2)];
        foreach ((nint h, int d) in windows) _os.WindowDesk[h] = d;

        _state.Rebuild(windows);

        Assert.Equal(2, _state.Desktops.Count);
        Assert.Equal(2, _os.Count);
        Assert.Equal([1, 2, 3, 4], Desk(0));
        Assert.Equal([5, 6], Desk(1));
        Assert.Equal(0, _os.WindowDesk[3]);
    }

    [Fact]
    public void UnmovableWindowIsNotTracked()
    {
        Open(1, 2, 3, 4);
        _os.Unmovable.Add(5);
        _os.WindowDesk[5] = 0;
        Assert.False(_state.Add(5));
        Assert.False(_state.IsManaged(5));
        Assert.Single(_state.Desktops);
    }

    [Fact]
    public void RemovingMiddleDesktopReindexesOwners()
    {
        Open(1, 2, 3, 4, 5, 6, 7, 8, 9);   // d0: 4, d1: 4, d2: [9]
        foreach (int h in Desk(1)) { _state.Remove(h); }
        // Each removal on d1 pulls from d2 until d2 is empty, then d1 drains.
        Assert.All(_state.Desktops, d => Assert.NotEmpty(d.Windows));
        foreach (nint h in _state.Desktops.SelectMany(d => d.Windows))
            Assert.Equal(_os.WindowDesk[h], _state.DesktopOf(h));
    }
}
