namespace Redirepl.Protocol;

/// <summary>
/// The stack of open aggregates that the parser and every renderer has to carry, since RESP
/// aggregates nest and arrive as a flat event stream.
/// </summary>
/// <remarks>
/// <para>
/// A mutable struct with a <c>ref</c> accessor rather than a class: frames are updated in place
/// once per element (bumping an index, decrementing a remaining count), and the whole point is
/// that walking a 100k-element array costs no allocation.
/// </para>
/// <para>
/// Depth is bounded only by what the server sends, so it grows by doubling. It never shrinks —
/// a session that saw one deeply nested reply keeps the array for the next one.
/// </para>
/// </remarks>
internal struct FrameStack<T>
    where T : struct
{
    private T[] _frames = new T[16];
    private int _depth;

    public FrameStack()
    {
    }

    public readonly int Depth => _depth;

    public readonly bool IsEmpty => _depth == 0;

    /// <summary>The innermost open aggregate. Only valid while <see cref="IsEmpty"/> is false.</summary>
    public readonly ref T Top => ref _frames[_depth - 1];

    /// <summary>
    /// A frame by absolute depth, for the one caller that has to reach past the top:
    /// <see cref="Redirepl.Rendering.TtyRenderer"/> defers a layout decision to the outermost
    /// aggregate it deferred through, which by then is several frames down.
    /// </summary>
    public readonly ref T this[int depth] => ref _frames[depth];

    public void Push(in T frame)
    {
        if (_depth == _frames.Length)
        {
            Array.Resize(ref _frames, _frames.Length * 2);
        }

        _frames[_depth++] = frame;
    }

    /// <summary>Removes the innermost frame and returns it, so a caller can read what it recorded.</summary>
    public ref T Pop() => ref _frames[--_depth];

    public void Clear() => _depth = 0;
}
