using System.Text;
using WinWM.Core;

namespace WinWM.App.Platform;

/// <summary>
/// Measures what Win+Arrow really does on this machine: for every Snap state, press each arrow
/// once on a test window and record the result in the transition table. Afterwards the planner
/// works from measured behaviour instead of built-in guesses.
/// </summary>
internal static class SnapSelfTest
{
    public sealed record Result(int Measured, int DifferedFromGuess, int Unreachable, int NativePairs, int Pairs, string Report);

    private static readonly SnapState[] StartStates =
    [
        SnapState.Normal, SnapState.Full, SnapState.Left, SnapState.Right,
        SnapState.TopLeft, SnapState.TopRight, SnapState.BottomLeft, SnapState.BottomRight,
    ];

    public static Result Run(SnapDriver snap, nint wnd, Action<string> progress)
    {
        Rect work = snap.WorkArea();
        var sb = new StringBuilder();
        sb.AppendLine($"Windows {Environment.OSVersion.Version}, work area {work}, snap={SystemChecks.SnapEnabled()}, " +
                      $"assist={SystemChecks.SnapAssistEnabled()}, IsWindowArranged={WindowArrangement.HasApi}");
        int measured = 0, differed = 0, unreachable = 0, step = 0;
        SnapKey[] keys = Enum.GetValues<SnapKey>();
        int total = StartStates.Length * keys.Length;

        foreach (SnapState start in StartStates)
        {
            foreach (SnapKey key in keys)
            {
                step++;
                progress($"Snap 自检 {step}/{total}：{start} + Win+{key}");
                if (!Reach(snap, wnd, start, work))
                {
                    sb.AppendLine($"{start,-12} + Win+{key,-5} : could not reach start state");
                    unreachable++;
                    continue;
                }
                SnapState? expected = snap.Table.Next(start, key);
                if (!SnapDriver.SendWinArrow(wnd, key))
                {
                    sb.AppendLine($"{start,-12} + Win+{key,-5} : key not sent");
                    unreachable++;
                    continue;
                }
                Observed after = snap.WaitTransition(wnd, snap.Observe(wnd, work), work);
                snap.Table.Learn(start, key, after.State, allowNoOp: true); // deliberate measurement
                measured++;
                bool same = expected == after.State;
                if (!same)
                    differed++;
                sb.AppendLine($"{start,-12} + Win+{key,-5} = {after,-16}{(same ? "" : $" (guess was {expected?.ToString() ?? "unknown"})")}");
                if (after.State == SnapState.Minimized)
                {
                    Native.ShowWindow(wnd, Native.SW_RESTORE);
                    SnapDriver.WaitSettled(wnd);
                }
            }
        }

        // Which slot-to-slot moves can now be done natively, and how many animations they take.
        int nativePairs = 0, pairs = 0;
        sb.AppendLine("plans:");
        foreach (SnapState from in StartStates)
        {
            var row = new StringBuilder($"  {from,-12}");
            foreach (Slot to in Enum.GetValues<Slot>())
            {
                IReadOnlyList<SnapKey>? plan = SnapPlanner.Plan(from, SnapStates.Of(to), snap.Table);
                pairs++;
                if (plan is not null)
                    nativePairs++;
                row.Append($" {to}:{(plan is null ? "direct" : plan.Count.ToString())}");
            }
            sb.AppendLine(row.ToString());
        }
        snap.TableChanged = true;
        sb.Insert(0, $"measured={measured} differed={differed} unreachable={unreachable} nativePlans={nativePairs}/{pairs}{Environment.NewLine}");
        return new Result(measured, differed, unreachable, nativePairs, pairs, sb.ToString());
    }

    /// <summary>Brings the test window into <paramref name="state"/>; true if it got there natively.</summary>
    private static bool Reach(SnapDriver snap, nint wnd, SnapState state, Rect work)
    {
        ResetToNormal(wnd, work);
        switch (state)
        {
            case SnapState.Normal:
                return snap.Observe(wnd, work).State == SnapState.Normal;
            case SnapState.Full:
                Native.ShowWindow(wnd, Native.SW_MAXIMIZE);
                SnapDriver.WaitSettled(wnd);
                return Native.IsZoomed(wnd);
        }
        // Halves straight from Normal; quarters via their half (first rows already measured).
        SnapKey side = state is SnapState.Left or SnapState.TopLeft or SnapState.BottomLeft ? SnapKey.Left : SnapKey.Right;
        if (!Press(snap, wnd, side, work))
            return false;
        if (state is SnapState.TopLeft or SnapState.TopRight)
            Press(snap, wnd, SnapKey.Up, work);
        else if (state is SnapState.BottomLeft or SnapState.BottomRight)
            Press(snap, wnd, SnapKey.Down, work);
        return snap.Observe(wnd, work).State == state;
    }

    private static bool Press(SnapDriver snap, nint wnd, SnapKey key, Rect work)
    {
        Observed before = snap.Observe(wnd, work);
        if (!SnapDriver.SendWinArrow(wnd, key))
            return false;
        snap.WaitTransition(wnd, before, work);
        return true;
    }

    private static void ResetToNormal(nint hwnd, Rect work)
    {
        if (Native.IsIconic(hwnd) || Native.IsZoomed(hwnd))
            Native.ShowWindow(hwnd, Native.SW_RESTORE);
        int w = work.Width * 2 / 5, h = work.Height * 2 / 5;
        Native.SetWindowPos(hwnd, 0, work.Left + work.Width / 4, work.Top + work.Height / 4, w, h, Native.SWP_NOZORDER);
        SnapDriver.WaitSettled(hwnd);
    }
}
