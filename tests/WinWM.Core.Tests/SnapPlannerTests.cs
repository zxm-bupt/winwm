using WinWM.Core;

namespace WinWM.Core.Tests;

public class SnapPlannerTests
{
    private static SnapState Simulate(SnapState from, IEnumerable<SnapKey> keys, TransitionTable table)
    {
        SnapState s = from;
        foreach (SnapKey k in keys)
        {
            s = table.Next(s, k) ?? throw new InvalidOperationException($"unknown edge {s}+{k}");
            Assert.NotEqual(SnapState.Minimized, s);
        }
        return s;
    }

    public static TheoryData<SnapState, SnapState> AllPairs()
    {
        var data = new TheoryData<SnapState, SnapState>();
        foreach (SnapState a in Enum.GetValues<SnapState>())
            foreach (SnapState b in Enum.GetValues<SnapState>())
                if (a != SnapState.Minimized && b is not (SnapState.Minimized or SnapState.Normal))
                    data.Add(a, b);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void EverySlotIsReachableWithoutMinimizing(SnapState from, SnapState to)
    {
        var table = new TransitionTable();
        IReadOnlyList<SnapKey>? plan = SnapPlanner.Plan(from, to, table);
        Assert.NotNull(plan);
        Assert.Equal(to, Simulate(from, plan, table));
    }

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void NeverMaximizesOnTheWayToAnotherSlot(SnapState from, SnapState to)
    {
        if (to == SnapState.Full || from == SnapState.Full)
            return;
        var table = new TransitionTable();
        SnapState s = from;
        foreach (SnapKey k in SnapPlanner.Plan(from, to, table)!)
        {
            s = table.Next(s, k)!.Value;
            Assert.NotEqual(SnapState.Full, s);
        }
    }

    [Theory]
    [InlineData(SnapState.Normal, SnapState.TopLeft, new[] { SnapKey.Left, SnapKey.Up })]
    [InlineData(SnapState.Full, SnapState.Right, new[] { SnapKey.Right })]
    [InlineData(SnapState.Left, SnapState.BottomLeft, new[] { SnapKey.Down })]
    [InlineData(SnapState.BottomRight, SnapState.BottomLeft, new[] { SnapKey.Left })]
    public void ShortestPaths(SnapState from, SnapState to, SnapKey[] expected) =>
        Assert.Equal(expected, SnapPlanner.Plan(from, to, new TransitionTable()));

    [Fact]
    public void LearnedTransitionOverridesGuess()
    {
        var table = new TransitionTable();
        Assert.Equal([SnapKey.Down], SnapPlanner.Plan(SnapState.Right, SnapState.BottomRight, table));

        Assert.True(table.Learn(SnapState.Right, SnapKey.Down, SnapState.Right, allowNoOp: true)); // measured: no effect
        IReadOnlyList<SnapKey>? plan = SnapPlanner.Plan(SnapState.Right, SnapState.BottomRight, table);
        Assert.NotNull(plan);
        Assert.NotEqual([SnapKey.Down], plan);
        Assert.Equal(SnapState.BottomRight, Simulate(SnapState.Right, plan, table));
    }

    [Fact]
    public void LearnedMinimizeIsNeverPlanned()
    {
        var table = new TransitionTable();
        table.Learn(SnapState.Left, SnapKey.Down, SnapState.Minimized);
        IReadOnlyList<SnapKey>? plan = SnapPlanner.Plan(SnapState.Left, SnapState.BottomLeft, table);
        if (plan is not null) // null = no safe native path; the window is placed directly
            Assert.Equal(SnapState.BottomLeft, Simulate(SnapState.Left, plan, table));
        Assert.NotEqual([SnapKey.Down], plan);
    }

    [Theory]
    [InlineData(SnapState.TopRight, SnapState.Right, new[] { SnapKey.Down })]       // 3 -> 2 windows
    [InlineData(SnapState.Right, SnapState.TopRight, new[] { SnapKey.Up })]         // 2 -> 3 windows
    [InlineData(SnapState.Left, SnapState.BottomLeft, new[] { SnapKey.Down })]      // 3 -> 4 windows
    [InlineData(SnapState.TopRight, SnapState.Left, new[] { SnapKey.Left, SnapKey.Down })]
    [InlineData(SnapState.Left, SnapState.Right, new[] { SnapKey.Left })]                // measured wrap-around
    public void CommonTilingTransitionsAreShort(SnapState from, SnapState to, SnapKey[] expected) =>
        Assert.Equal(expected, SnapPlanner.Plan(from, to, new TransitionTable()));

    [Fact]
    public void NoEffectIsOnlyLearnedWhenAllowed()
    {
        var table = new TransitionTable();
        Assert.False(table.Learn(SnapState.Normal, SnapKey.Left, SnapState.Normal)); // e.g. key lost
        Assert.Equal(SnapState.Left, table.Next(SnapState.Normal, SnapKey.Left));
        Assert.True(table.Learn(SnapState.Normal, SnapKey.Left, SnapState.Normal, allowNoOp: true));
        Assert.NotEqual([SnapKey.Left], SnapPlanner.Plan(SnapState.Normal, SnapState.Left, table));
    }

    [Fact]
    public void ExcludedTransitionIsRoutedAround()
    {
        var table = new TransitionTable();
        var exclude = new HashSet<(SnapState, SnapKey)> { (SnapState.Right, SnapKey.Up) };
        IReadOnlyList<SnapKey>? plan = SnapPlanner.Plan(SnapState.Right, SnapState.TopRight, table, exclude);
        Assert.NotNull(plan);
        Assert.NotEqual([SnapKey.Up], plan);
        Assert.Equal(SnapState.TopRight, Simulate(SnapState.Right, plan, table));
    }

    [Fact]
    public void TableRoundTrips()
    {
        var a = new TransitionTable();
        a.Learn(SnapState.Right, SnapKey.Left, SnapState.Left);
        a.Learn(SnapState.TopLeft, SnapKey.Down, SnapState.Left);
        var b = new TransitionTable();
        b.Import(a.Export());
        Assert.Equal(2, b.LearnedCount);
        Assert.Equal(SnapState.Left, b.Next(SnapState.Right, SnapKey.Left));
        Assert.True(b.IsLearned(SnapState.TopLeft, SnapKey.Down));
    }

    [Fact]
    public void MinimizedOrUnchangedFromIsHandled()
    {
        var table = new TransitionTable();
        Assert.Null(SnapPlanner.Plan(SnapState.Minimized, SnapState.Left, table));
        Assert.Empty(SnapPlanner.Plan(SnapState.Left, SnapState.Left, table)!);
        Assert.False(table.Learn(SnapState.Minimized, SnapKey.Up, SnapState.Full));
    }
}
