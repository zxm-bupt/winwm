namespace WinWM.Core;

/// <summary>What the taskbar indicator shows: the window count of each virtual desktop and the current one.</summary>
public sealed record DesktopSnapshot(IReadOnlyList<int> WindowCounts, int Current, bool Paused)
{
    public bool Equals(DesktopSnapshot? other) =>
        other is not null && Current == other.Current && Paused == other.Paused
        && WindowCounts.SequenceEqual(other.WindowCounts);

    public override int GetHashCode() => HashCode.Combine(Current, Paused, WindowCounts.Count);
}
