using System.IO.Pipelines;
using Redirepl.Protocol;

namespace Redirepl.Rendering;

/// <summary>One open aggregate, for the renderers that only need to know where its siblings are.</summary>
internal struct AggregateFrame
{
    public RespType Type;

    /// <summary>Elements written so far; for maps and attributes, keys are even and values odd.</summary>
    public long Index;
}

/// <summary>
/// The element bookkeeping and attribute handling shared by the three machine-readable formats —
/// raw, JSON and CSV (DESIGN.md §7.2, §7.3).
/// </summary>
/// <remarks>
/// <para>
/// All three drop <c>|</c> attribute frames rather than rendering them, for the same reason in each
/// case: the output is a payload channel, and out-of-band metadata mixed into it would corrupt the
/// value (raw) or put two documents on one line (JSON, CSV).
/// </para>
/// <para>
/// The rule that is easy to get wrong, and the reason this lives in one place: skipping an
/// attribute means it must not consume an element slot in its parent <em>either</em>. Otherwise a
/// leading attribute makes the element it decorates look like the second element, and the format
/// emits a stray separator in front of it. <c>A_nested_attribute_does_not_consume_an_element_of_its_aggregate</c>
/// covers it.
/// </para>
/// </remarks>
public abstract class AttributeSkippingRenderer : IRespVisitor
{
    private FrameStack<AggregateFrame> _stack = new();

    /// <summary>Depth at which an attribute started, or -1 when not inside one.</summary>
    private int _skipDepth = -1;

    private protected AttributeSkippingRenderer()
    {
    }

    /// <summary>True while inside an attribute frame, so nothing should be written.</summary>
    private protected bool Skipping => _skipDepth >= 0;

    private protected int Depth => _stack.Depth;

    /// <summary>The innermost open aggregate. Only valid while <see cref="Depth"/> is above zero.</summary>
    private protected ref AggregateFrame Top => ref _stack.Top;

    public void OnReplyStart()
    {
        _stack.Clear();
        _skipDepth = -1;
    }

    public abstract void OnReplyEnd();

    public void OnScalar(in RespScalar value)
    {
        if (Skipping)
        {
            return;
        }

        BeginElement();
        WriteScalar(value);
        AdvanceIndex();
    }

    public void OnAggregateStart(RespType type, long count)
    {
        if (Skipping)
        {
            _stack.Push(new AggregateFrame { Type = type });
            return;
        }

        if (type == RespType.Attribute)
        {
            _skipDepth = _stack.Depth;
            _stack.Push(new AggregateFrame { Type = type });
            return;
        }

        BeginElement();
        WriteAggregateStart(type, count);
        _stack.Push(new AggregateFrame { Type = type });
    }

    public void OnAggregateEnd(RespType type)
    {
        _stack.Pop();

        if (Skipping)
        {
            if (_stack.Depth == _skipDepth)
            {
                _skipDepth = -1;
            }

            return;
        }

        WriteAggregateEnd(type);
        AdvanceIndex();
    }

    public async ValueTask OnStreamedStringAsync(
        RespType type,
        long length,
        ReadOnlyMemory<byte> verbatimEncoding,
        PipeReader body,
        CancellationToken cancellationToken)
    {
        if (Skipping)
        {
            // Left undrained on purpose: RespReader discards whatever a visitor did not read.
            return;
        }

        BeginElement();
        await WriteStreamedAsync(type, body, cancellationToken).ConfigureAwait(false);
        AdvanceIndex();
    }

    /// <summary>Writes whatever separates this element from the previous sibling.</summary>
    private protected abstract void BeginElement();

    private protected abstract void WriteScalar(in RespScalar value);

    private protected abstract ValueTask WriteStreamedAsync(
        RespType type,
        PipeReader body,
        CancellationToken cancellationToken);

    /// <summary>Writes an aggregate's opening delimiter, if the format has one.</summary>
    private protected virtual void WriteAggregateStart(RespType type, long count)
    {
    }

    /// <summary>Writes an aggregate's closing delimiter, if the format has one.</summary>
    private protected virtual void WriteAggregateEnd(RespType type)
    {
    }

    /// <summary>
    /// Records that an element finished. Overridden where a format writes something between a map
    /// key and its value.
    /// </summary>
    private protected virtual void AdvanceIndex()
    {
        if (_stack.Depth > 0)
        {
            _stack.Top.Index++;
        }
    }
}
