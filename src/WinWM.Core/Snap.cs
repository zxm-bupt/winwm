namespace WinWM.Core;

/// <summary>The Snap state of a window as Windows sees it.</summary>
public enum SnapState
{
    /// <summary>Not snapped (floating), wherever it is.</summary>
    Normal,
    Full,
    Left,
    Right,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
    Minimized,
}

/// <summary>The arrow pressed together with the Windows key.</summary>
public enum SnapKey { Left, Right, Up, Down }

public static class SnapStates
{
    public static SnapState Of(Slot slot) => slot switch
    {
        Slot.Full => SnapState.Full,
        Slot.LeftHalf => SnapState.Left,
        Slot.RightHalf => SnapState.Right,
        Slot.TopLeft => SnapState.TopLeft,
        Slot.TopRight => SnapState.TopRight,
        Slot.BottomLeft => SnapState.BottomLeft,
        Slot.BottomRight => SnapState.BottomRight,
        _ => throw new ArgumentOutOfRangeException(nameof(slot)),
    };
}

/// <summary>
/// What Win+Arrow does from each Snap state. Starts from built-in defaults (measured on Windows 11
/// 25H2) and is corrected by observation on the user's machine: every transition the driver actually sees is recorded as learned and
/// overrides the guess (persisted between runs, filled completely by the Snap self-test).
/// </summary>
public sealed class TransitionTable
{
    // Measured on Windows 11 25H2 (build 26200) by the Snap self-test. Note that horizontal keys
    // wrap around: Win+Left on the left half goes to the right half, and likewise for quarters.
    private static readonly Dictionary<(SnapState, SnapKey), SnapState> Guesses = new()
    {
        [(SnapState.Normal, SnapKey.Left)] = SnapState.Left,
        [(SnapState.Normal, SnapKey.Right)] = SnapState.Right,
        [(SnapState.Normal, SnapKey.Up)] = SnapState.Full,
        [(SnapState.Normal, SnapKey.Down)] = SnapState.Minimized,

        [(SnapState.Full, SnapKey.Left)] = SnapState.Left,
        [(SnapState.Full, SnapKey.Right)] = SnapState.Right,
        [(SnapState.Full, SnapKey.Down)] = SnapState.Normal,

        [(SnapState.Left, SnapKey.Left)] = SnapState.Right,
        [(SnapState.Left, SnapKey.Right)] = SnapState.Normal,
        [(SnapState.Left, SnapKey.Up)] = SnapState.TopLeft,
        [(SnapState.Left, SnapKey.Down)] = SnapState.BottomLeft,

        [(SnapState.Right, SnapKey.Left)] = SnapState.Normal,
        [(SnapState.Right, SnapKey.Right)] = SnapState.Left,
        [(SnapState.Right, SnapKey.Up)] = SnapState.TopRight,
        [(SnapState.Right, SnapKey.Down)] = SnapState.BottomRight,

        [(SnapState.TopLeft, SnapKey.Left)] = SnapState.TopRight,
        [(SnapState.TopLeft, SnapKey.Right)] = SnapState.TopRight,
        [(SnapState.TopLeft, SnapKey.Up)] = SnapState.Full,
        [(SnapState.TopLeft, SnapKey.Down)] = SnapState.Left,

        [(SnapState.TopRight, SnapKey.Left)] = SnapState.TopLeft,
        [(SnapState.TopRight, SnapKey.Right)] = SnapState.TopLeft,
        [(SnapState.TopRight, SnapKey.Up)] = SnapState.Full,
        [(SnapState.TopRight, SnapKey.Down)] = SnapState.Right,

        [(SnapState.BottomLeft, SnapKey.Left)] = SnapState.BottomRight,
        [(SnapState.BottomLeft, SnapKey.Right)] = SnapState.BottomRight,
        [(SnapState.BottomLeft, SnapKey.Up)] = SnapState.Left,
        [(SnapState.BottomLeft, SnapKey.Down)] = SnapState.Minimized,

        [(SnapState.BottomRight, SnapKey.Left)] = SnapState.BottomLeft,
        [(SnapState.BottomRight, SnapKey.Right)] = SnapState.BottomLeft,
        [(SnapState.BottomRight, SnapKey.Up)] = SnapState.Right,
        [(SnapState.BottomRight, SnapKey.Down)] = SnapState.Minimized,
    };

    private readonly Dictionary<(SnapState, SnapKey), SnapState> _learned = [];

    public int LearnedCount => _learned.Count;

    public bool IsLearned(SnapState from, SnapKey key) => _learned.ContainsKey((from, key));

    /// <summary>Expected result, or null if unknown (such edges are never planned).</summary>
    public SnapState? Next(SnapState from, SnapKey key) =>
        _learned.TryGetValue((from, key), out SnapState s) ? s
        : Guesses.TryGetValue((from, key), out SnapState g) ? g
        : null;

    /// <summary>Records an observed transition. Returns true if the table changed.</summary>
    /// <param name="allowNoOp">
    /// Record "the key had no effect". Off during normal tiling: a key that was not delivered
    /// (timing, focus) must not permanently disable a working transition. The self-test sets it.
    /// </param>
    public bool Learn(SnapState from, SnapKey key, SnapState to, bool allowNoOp = false)
    {
        if (from == SnapState.Minimized || (to == from && !allowNoOp)
            || (_learned.TryGetValue((from, key), out SnapState old) && old == to))
            return false;
        _learned[(from, key)] = to;
        return true;
    }

    public Dictionary<string, string> Export() =>
        _learned.ToDictionary(kv => $"{kv.Key.Item1}+{kv.Key.Item2}", kv => kv.Value.ToString());

    public void Import(IReadOnlyDictionary<string, string> entries)
    {
        foreach ((string key, string value) in entries)
        {
            string[] parts = key.Split('+');
            if (parts.Length == 2
                && Enum.TryParse(parts[0], out SnapState from)
                && Enum.TryParse(parts[1], out SnapKey k)
                && Enum.TryParse(value, out SnapState to))
                _learned[(from, k)] = to;
        }
    }
}

/// <summary>Computes the shortest Win+Arrow sequence between two Snap states.</summary>
public static class SnapPlanner
{
    public const int MaxKeys = 4;

    /// <summary>Cost reported when no native path exists (the window is placed directly instead).</summary>
    public const int FallbackCost = 6;

    /// <summary>
    /// Shortest key sequence from <paramref name="from"/> to <paramref name="to"/>, or null if none.
    /// Never passes through Minimized, and never through Full (maximized) unless Full is the
    /// target. Detours through Normal (restore) cost extra. Null means: place the window directly.
    /// </summary>
    /// <param name="exclude">Transitions that just failed and must not be tried again now.</param>
    public static IReadOnlyList<SnapKey>? Plan(SnapState from, SnapState to, TransitionTable table,
        IReadOnlySet<(SnapState, SnapKey)>? exclude = null)
    {
        if (from == to)
            return [];
        if (from == SnapState.Minimized || to == SnapState.Minimized)
            return null;

        var dist = new Dictionary<SnapState, double> { [from] = 0 };
        var prev = new Dictionary<SnapState, (SnapState State, SnapKey Key)>();
        var done = new HashSet<SnapState>();
        var queue = new PriorityQueue<SnapState, double>();
        queue.Enqueue(from, 0);

        while (queue.TryDequeue(out SnapState s, out double d))
        {
            if (!done.Add(s))
                continue;
            if (s == to)
                break;
            foreach (SnapKey key in Enum.GetValues<SnapKey>())
            {
                if (exclude?.Contains((s, key)) == true)
                    continue;
                if (table.Next(s, key) is not SnapState n || n == s || n == SnapState.Minimized)
                    continue;
                if (n == SnapState.Full && to != SnapState.Full)
                    continue;
                double cost = d + EdgeCost(table, s, key, n, to);
                if (cost < dist.GetValueOrDefault(n, double.MaxValue))
                {
                    dist[n] = cost;
                    prev[n] = (s, key);
                    queue.Enqueue(n, cost);
                }
            }
        }

        if (!prev.ContainsKey(to))
            return null;
        var path = new List<SnapKey>();
        for (SnapState s = to; s != from; s = prev[s].State)
            path.Add(prev[s].Key);
        path.Reverse();
        return path.Count <= MaxKeys ? path : null;
    }

    /// <summary>Number of Snap animations needed, or <see cref="FallbackCost"/>.</summary>
    public static int Cost(SnapState from, SnapState to, TransitionTable table) =>
        Plan(from, to, table)?.Count ?? FallbackCost;

    private static double EdgeCost(TransitionTable table, SnapState from, SnapKey key, SnapState next, SnapState target)
    {
        double cost = table.IsLearned(from, key) ? 1.0 : 1.3; // prefer verified behaviour
        if (next == SnapState.Normal && target != SnapState.Normal)
            cost += 0.5; // restore animation back to the floating rect
        return cost;
    }
}
