using System.IO.Pipelines;
using Redirepl.Protocol;

namespace Redirepl.Rendering;

/// <summary>
/// Renders out-of-band <c>&gt;</c> push frames through the normal renderer, tagged with a
/// <c>(push)</c> marker so they are distinguishable from the reply they interleave with
/// (DESIGN.md §7.1).
/// </summary>
/// <remarks>
/// redis-cli prints pushes as bare arrays with no marker, which makes an invalidation message
/// indistinguishable from a command's own reply; this is a deliberate, documented improvement.
/// </remarks>
public sealed class PushPrefixVisitor : IRespVisitor
{
    private static ReadOnlySpan<byte> Marker => "(push) "u8;

    private readonly IRespVisitor _inner;
    private readonly OutputSink _sink;

    public PushPrefixVisitor(IRespVisitor inner, OutputSink sink)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(sink);
        _inner = inner;
        _sink = sink;
    }

    public void OnReplyStart()
    {
        // Indent the reply by the marker width so a multi-element push stays aligned under it.
        if (_inner is IIndentedVisitor indented)
        {
            indented.BaseIndent = Marker.Length;
        }

        _inner.OnReplyStart();
        _sink.Write(Marker);
    }

    public void OnReplyEnd()
    {
        _inner.OnReplyEnd();
        if (_inner is IIndentedVisitor indented)
        {
            indented.BaseIndent = 0;
        }
    }

    public void OnScalar(in RespScalar value) => _inner.OnScalar(value);

    public void OnAggregateStart(RespType type, long count) => _inner.OnAggregateStart(type, count);

    public void OnAggregateEnd(RespType type) => _inner.OnAggregateEnd(type);

    public ValueTask OnStreamedStringAsync(
        RespType type,
        long length,
        ReadOnlyMemory<byte> verbatimEncoding,
        PipeReader body,
        CancellationToken cancellationToken)
        => _inner.OnStreamedStringAsync(type, length, verbatimEncoding, body, cancellationToken);
}
