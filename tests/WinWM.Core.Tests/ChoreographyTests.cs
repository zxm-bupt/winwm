using WinWM.Core;

namespace WinWM.Core.Tests;

public class ChoreographyTests
{
    private static readonly Rect Work = new(0, 0, 2560, 1440);
    private static readonly nint A = 10, B = 20, C = 30;

    private static bool Overlap(Slot x, Slot y)
    {
        Rect a = Layout.RectOf(x, Work), b = Layout.RectOf(y, Work);
        return a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public void ThreeSingleKeyMovesWithoutOverlap(bool mirrored, int focusIndex)
    {
        var table = new TransitionTable();
        IReadOnlyList<Slot> start = Layout.SlotsFor(3, mirrored);
        var slot = new Dictionary<nint, Slot> { [A] = start[0], [B] = start[1], [C] = start[2] };
        Choreography.Plan plan = Choreography.Focus3([A, B, C], mirrored, focusIndex)!;

        Assert.Equal(3, plan.Steps.Count);
        foreach ((nint h, Slot to) in plan.Steps)
        {
            IReadOnlyList<SnapKey>? keys = SnapPlanner.Plan(SnapStates.Of(slot[h]), SnapStates.Of(to), table);
            Assert.NotNull(keys);
            Assert.Single(keys);                       // exactly one Win+Arrow per window
            foreach ((nint other, Slot os) in slot)
                if (other != h)
                    Assert.False(Overlap(to, os), $"{h} -> {to} overlaps {other} at {os}");
            slot[h] = to;
        }

        // Final layout matches the plan's order and orientation.
        IReadOnlyList<Slot> end = Layout.SlotsFor(3, plan.Mirrored);
        for (int i = 0; i < 3; i++)
            Assert.Equal(end[i], slot[plan.Order[i]]);
        nint[] abc = [A, B, C];
        Assert.Equal(abc[focusIndex], plan.Order[0]);
        Assert.NotEqual(mirrored, plan.Mirrored);       // the half always switches sides
    }

    // The four cases as specified (A, B, C in slot order of the starting layout).
    [Fact]
    public void LeftHalfClickTopRight() => Expect(false, 1,
        [(A, Slot.TopLeft), (C, Slot.BottomLeft), (B, Slot.RightHalf)]);

    [Fact]
    public void LeftHalfClickBottomRight() => Expect(false, 2,
        [(A, Slot.BottomLeft), (B, Slot.TopLeft), (C, Slot.RightHalf)]);

    // Mirrored order is [right half, bottom-left, top-left]: here C right, B bottom-left, A top-left.
    [Fact]
    public void RightHalfClickTopLeft()
    {
        Choreography.Plan p = Choreography.Focus3([C, B, A], mirrored: true, focusIndex: 2)!;
        Assert.Equal([(C, Slot.TopRight), (B, Slot.BottomRight), (A, Slot.LeftHalf)], p.Steps);
    }

    [Fact]
    public void RightHalfClickBottomLeft()
    {
        Choreography.Plan p = Choreography.Focus3([C, B, A], mirrored: true, focusIndex: 1)!;
        Assert.Equal([(C, Slot.BottomRight), (A, Slot.TopRight), (B, Slot.LeftHalf)], p.Steps);
    }

    /// <summary>Simulates a plan with the measured table: one key per step, no overlaps.</summary>
    private static Dictionary<nint, Slot> Simulate(Dictionary<nint, Slot> slot,
        IEnumerable<(nint Hwnd, Slot Slot)> steps, Dictionary<nint, SnapState>? floating = null)
    {
        var table = new TransitionTable();
        foreach ((nint h, Slot to) in steps)
        {
            SnapState from = slot.TryGetValue(h, out Slot cur) ? SnapStates.Of(cur) : floating![h];
            IReadOnlyList<SnapKey>? keys = SnapPlanner.Plan(from, SnapStates.Of(to), table);
            Assert.NotNull(keys);
            Assert.Single(keys);
            foreach ((nint other, Slot os) in slot)
                if (other != h)
                    Assert.False(Overlap(to, os), $"{h} -> {to} overlaps {other} at {os}");
            slot[h] = to;
        }
        return slot;
    }

    [Fact]
    public void Open3IsFourSingleKeyMovesWithoutOverlap()
    {
        nint n = 40;
        Choreography.Plan plan = Choreography.Open3(A, B, n);
        Assert.Equal([(A, Slot.TopLeft), (B, Slot.BottomRight), (A, Slot.TopRight), (n, Slot.LeftHalf)], plan.Steps);
        var slot = new Dictionary<nint, Slot> { [A] = Slot.LeftHalf, [B] = Slot.RightHalf };
        Simulate(slot, plan.Steps, new() { [n] = SnapState.Normal });
        Assert.Equal(Slot.LeftHalf, slot[n]);
        Assert.Equal(Slot.TopRight, slot[A]);
        Assert.Equal(Slot.BottomRight, slot[B]);
        Assert.Equal([n, A, B], plan.Order);
    }

    [Theory]
    [InlineData(false, 0, 3)]
    [InlineData(false, 1, 1)]
    [InlineData(false, 2, 1)]
    [InlineData(true, 0, 3)]
    [InlineData(true, 1, 1)]
    [InlineData(true, 2, 1)]
    public void Close3EndsInTwoHalvesWithSingleKeyMoves(bool mirrored, int closed, int expectedSteps)
    {
        nint[] w = [A, B, C];
        IReadOnlyList<Slot> start = Layout.SlotsFor(3, mirrored);
        var slot = new Dictionary<nint, Slot>();
        for (int i = 0; i < 3; i++)
            if (i != closed)
                slot[w[i]] = start[i];
        Choreography.Plan plan = Choreography.Close3(w, mirrored, closed);
        Assert.Equal(expectedSteps, plan.Steps.Count);
        Simulate(slot, plan.Steps);
        Assert.Equal(Slot.LeftHalf, slot[plan.Order[0]]);
        Assert.Equal(Slot.RightHalf, slot[plan.Order[1]]);
    }

    [Fact]
    public void ClickingTheHalfNeedsNoPlan() => Assert.Null(Choreography.Focus3([A, B, C], false, 0));

    private static void Expect(bool mirrored, int focusIndex, (nint, Slot)[] steps) =>
        Assert.Equal(steps, Choreography.Focus3([A, B, C], mirrored, focusIndex)!.Steps);
}
