namespace WinWM.Core;

/// <summary>
/// Hand-designed move sequences in which every step is one native Snap and windows never overlap:
/// a window first steps into a free quarter, the others follow into the space it left.
/// </summary>
public static class Choreography
{
    /// <summary>Result of <see cref="Focus3"/>.</summary>
    /// <param name="Steps">Moves in execution order.</param>
    /// <param name="Mirrored">Whether the half ends on the right (see <see cref="Layout.SlotsFor"/>).</param>
    /// <param name="Order">Windows in the slot order of the new layout.</param>
    public sealed record Plan(IReadOnlyList<(nint Hwnd, Slot Slot)> Steps, bool Mirrored, IReadOnlyList<nint> Order);

    /// <summary>
    /// 3 windows (one half + two quarters in the other column): the clicked quarter grows into the
    /// half of its own column, so the half switches sides. Three single-key moves:
    /// <list type="number">
    /// <item>the half shrinks into the quarter of its column in the clicked window's row;</item>
    /// <item>the other quarter moves across into the remaining quarter of that column;</item>
    /// <item>the clicked window grows into its column's half.</item>
    /// </list>
    /// Example, A left half, B top-right, C bottom-right — click B: A → top-left, C → bottom-left,
    /// B → right half. Returns null if <paramref name="focusIndex"/> is the half already.
    /// </summary>
    /// <param name="windows">Windows in <see cref="Layout.SlotsFor"/>(3, <paramref name="mirrored"/>) order.</param>
    public static Plan? Focus3(IReadOnlyList<nint> windows, bool mirrored, int focusIndex)
    {
        if (windows.Count != 3)
            throw new ArgumentException("Focus3 needs exactly 3 windows", nameof(windows));
        if (focusIndex is < 1 or > 2)
            return null;

        IReadOnlyList<Slot> slots = Layout.SlotsFor(3, mirrored);
        int otherIndex = 3 - focusIndex;
        nint half = windows[0], focus = windows[focusIndex], other = windows[otherIndex];
        Slot focusSlot = slots[focusIndex], otherSlot = slots[otherIndex];

        Slot halfTo = Layout.MirrorHorizontally(focusSlot);  // same row as the clicked window
        Slot otherTo = Layout.MirrorHorizontally(otherSlot); // straight across
        Slot focusTo = Layout.HalfOf(focusSlot)!.Value;      // grow within its column

        bool newMirrored = focusTo == Slot.RightHalf;
        IReadOnlyList<Slot> newSlots = Layout.SlotsFor(3, newMirrored);
        var final = new Dictionary<Slot, nint> { [focusTo] = focus, [halfTo] = half, [otherTo] = other };
        return new Plan(
            [(half, halfTo), (other, otherTo), (focus, focusTo)],
            newMirrored,
            [.. newSlots.Select(s => final[s])]);
    }

    /// <summary>
    /// 2 → 3 windows, one key each: <paramref name="left"/> shrinks to top-left (Win+Up),
    /// <paramref name="right"/> shrinks to bottom-right (Win+Down), <paramref name="left"/> moves
    /// across to top-right (Win+Right), then the new window takes the left half (Win+Left).
    /// Result: [new left half, left top-right, right bottom-right].
    /// </summary>
    public static Plan Open3(nint left, nint right, nint newWindow) => new(
        [(left, Slot.TopLeft), (right, Slot.BottomRight), (left, Slot.TopRight), (newWindow, Slot.LeftHalf)],
        Mirrored: false,
        [newWindow, left, right]);

    /// <summary>
    /// 3 → 2 windows after <paramref name="windows"/>[<paramref name="closedIndex"/>] closed.
    /// <list type="bullet">
    /// <item>A quarter closed: the other quarter grows into its column's half.</item>
    /// <item>The half closed: the top quarter moves across into the empty column, the bottom
    /// quarter grows into its column's half, then the top one grows into the other half.</item>
    /// </list>
    /// </summary>
    /// <param name="windows">Windows in <see cref="Layout.SlotsFor"/>(3, <paramref name="mirrored"/>) order, before closing.</param>
    public static Plan Close3(IReadOnlyList<nint> windows, bool mirrored, int closedIndex)
    {
        if (windows.Count != 3 || closedIndex is < 0 or > 2)
            throw new ArgumentException("Close3 needs 3 windows and a valid index");
        IReadOnlyList<Slot> slots = Layout.SlotsFor(3, mirrored);
        var at = new Dictionary<Slot, nint>();
        for (int i = 0; i < 3; i++)
            if (i != closedIndex)
                at[slots[i]] = windows[i];

        var steps = new List<(nint, Slot)>();
        var final = new Dictionary<Slot, nint>();
        if (closedIndex == 0)
        {
            Slot topSlot = at.Keys.Single(s => s is Slot.TopLeft or Slot.TopRight);
            Slot bottomSlot = at.Keys.Single(s => s is Slot.BottomLeft or Slot.BottomRight);
            Slot topAcross = Layout.MirrorHorizontally(topSlot);
            steps.Add((at[topSlot], topAcross));                              // Win+Left/Right
            steps.Add((at[bottomSlot], Layout.HalfOf(bottomSlot)!.Value));    // Win+Up
            steps.Add((at[topSlot], Layout.HalfOf(topAcross)!.Value));        // Win+Down
            final[Layout.HalfOf(bottomSlot)!.Value] = at[bottomSlot];
            final[Layout.HalfOf(topAcross)!.Value] = at[topSlot];
        }
        else
        {
            Slot halfSlot = slots[0];
            Slot quarter = slots[3 - closedIndex];
            Slot grown = Layout.HalfOf(quarter)!.Value;
            steps.Add((at[quarter], grown));
            final[halfSlot] = at[halfSlot];
            final[grown] = at[quarter];
        }
        return new Plan(steps, Mirrored: false, [final[Slot.LeftHalf], final[Slot.RightHalf]]);
    }
}
