namespace WinWM.Core;

/// <summary>Screen rectangle in physical pixels; Right/Bottom are exclusive.</summary>
public readonly record struct Rect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>A native Snap position.</summary>
public enum Slot
{
    Full,
    LeftHalf,
    RightHalf,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
}

/// <summary>Maps window counts to Snap slots and rectangles.</summary>
public static class Layout
{
    public const int MaxPerDesktop = 4;

    private static readonly Slot[][] SlotTable =
    [
        [],
        [Slot.Full],
        [Slot.LeftHalf, Slot.RightHalf],
        [Slot.LeftHalf, Slot.TopRight, Slot.BottomRight],
        [Slot.TopLeft, Slot.TopRight, Slot.BottomLeft, Slot.BottomRight],
    ];

    /// <summary>3-window layout with the half on the right; clockwise order right → bottom-left → top-left.</summary>
    private static readonly Slot[] MirroredThree = [Slot.RightHalf, Slot.BottomLeft, Slot.TopLeft];

    /// <summary>
    /// Slots for a desktop with <paramref name="count"/> windows; index 0 is the "primary" slot.
    /// For 3 windows the order is clockwise, so rotating the window list rotates the windows
    /// clockwise on screen. <paramref name="mirrored"/> puts the half on the right (only for 3).
    /// </summary>
    public static IReadOnlyList<Slot> SlotsFor(int count, bool mirrored = false) =>
        count == 3 && mirrored ? MirroredThree
        : count >= 0 && count < SlotTable.Length ? SlotTable[count] : [];

    /// <summary>The slot at the opposite position (rotated 180° around the screen centre).</summary>
    public static Slot Rotate180(Slot slot) => slot switch
    {
        Slot.LeftHalf => Slot.RightHalf,
        Slot.RightHalf => Slot.LeftHalf,
        Slot.TopLeft => Slot.BottomRight,
        Slot.BottomRight => Slot.TopLeft,
        Slot.TopRight => Slot.BottomLeft,
        Slot.BottomLeft => Slot.TopRight,
        _ => slot,
    };

    /// <summary>The slot at the same height in the other column (left ↔ right).</summary>
    public static Slot MirrorHorizontally(Slot slot) => slot switch
    {
        Slot.LeftHalf => Slot.RightHalf,
        Slot.RightHalf => Slot.LeftHalf,
        Slot.TopLeft => Slot.TopRight,
        Slot.TopRight => Slot.TopLeft,
        Slot.BottomLeft => Slot.BottomRight,
        Slot.BottomRight => Slot.BottomLeft,
        _ => slot,
    };

    /// <summary>The other quarter in the same column (top-left ↔ bottom-left, top-right ↔ bottom-right).</summary>
    public static Slot? ColumnMate(Slot slot) => slot switch
    {
        Slot.TopLeft => Slot.BottomLeft,
        Slot.BottomLeft => Slot.TopLeft,
        Slot.TopRight => Slot.BottomRight,
        Slot.BottomRight => Slot.TopRight,
        _ => null,
    };

    public static Rect RectOf(Slot slot, Rect work)
    {
        int midX = work.Left + work.Width / 2;
        int midY = work.Top + work.Height / 2;
        return slot switch
        {
            Slot.Full => work,
            Slot.LeftHalf => work with { Right = midX },
            Slot.RightHalf => work with { Left = midX },
            Slot.TopLeft => new Rect(work.Left, work.Top, midX, midY),
            Slot.TopRight => new Rect(midX, work.Top, work.Right, midY),
            Slot.BottomLeft => new Rect(work.Left, midY, midX, work.Bottom),
            Slot.BottomRight => new Rect(midX, midY, work.Right, work.Bottom),
            _ => throw new ArgumentOutOfRangeException(nameof(slot)),
        };
    }

    /// <summary>Windows narrower/shorter than this fraction of the work area are never a slot.</summary>
    private const double MinFraction = 0.15;

    /// <summary>
    /// Identifies the slot by which work-area edges the window touches, not by its exact size. A
    /// window resized by dragging the shared border between snapped windows keeps its slot.
    /// Returns null for a window that does not sit in any slot.
    /// </summary>
    public static Slot? Classify(Rect frame, Rect work, int tolerance = -1)
    {
        if (tolerance < 0)
            tolerance = Math.Max(8, Math.Min(work.Width, work.Height) / 50);
        bool Near(int a, int b) => Math.Abs(a - b) <= tolerance;

        bool l = Near(frame.Left, work.Left), r = Near(frame.Right, work.Right);
        bool t = Near(frame.Top, work.Top), b = Near(frame.Bottom, work.Bottom);
        double fw = (double)frame.Width / work.Width, fh = (double)frame.Height / work.Height;
        bool partW = fw >= MinFraction && fw <= 1 - MinFraction;
        bool partH = fh >= MinFraction && fh <= 1 - MinFraction;

        return (l, r, t, b) switch
        {
            (true, true, true, true) => Slot.Full,
            (true, false, true, true) when partW => Slot.LeftHalf,
            (false, true, true, true) when partW => Slot.RightHalf,
            (true, false, true, false) when partW && partH => Slot.TopLeft,
            (false, true, true, false) when partW && partH => Slot.TopRight,
            (true, false, false, true) when partW && partH => Slot.BottomLeft,
            (false, true, false, true) when partW && partH => Slot.BottomRight,
            _ => null,
        };
    }

    /// <summary>The half that a quarter is reached from (Win+Left/Right, then Win+Up/Down).</summary>
    public static Slot? HalfOf(Slot slot) => slot switch
    {
        Slot.TopLeft or Slot.BottomLeft => Slot.LeftHalf,
        Slot.TopRight or Slot.BottomRight => Slot.RightHalf,
        _ => null,
    };
}
