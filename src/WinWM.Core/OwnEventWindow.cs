namespace WinWM.Core;

/// <summary>
/// Decides whether a window event was caused by our own actions. Events stamped between the
/// start of the last operation that actually did something and a short grace period after it are
/// ours. Operations that did nothing (e.g. the periodic desktop poll) must not open a window:
/// otherwise the poll suppresses every user event, including focus changes.
/// Times are GetTickCount values; all arithmetic is wrap-safe.
/// </summary>
public sealed class OwnEventWindow(uint graceMs)
{
    private int _depth;
    private uint _opStart;
    private uint _from, _until;
    private bool _active;

    public bool Busy => _depth > 0;

    public void Begin(uint now)
    {
        if (_depth++ == 0)
            _opStart = now;
    }

    /// <param name="acted">True if the operation moved, focused or switched anything.</param>
    public void End(uint now, bool acted)
    {
        if (_depth == 0)
            throw new InvalidOperationException("End without Begin");
        if (--_depth == 0 && acted)
        {
            _from = _opStart;
            _until = now + graceMs;
            _active = true;
        }
    }

    public bool IsOwn(uint eventTime) =>
        _depth > 0 || (_active && eventTime - _from <= _until - _from);
}
