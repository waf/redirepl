using System.IO.Pipelines;

namespace Redirepl.Protocol;

/// <summary>
/// Streaming consumer of a single RESP reply. <see cref="RespReader"/> pushes events in wire order
/// as bytes arrive, so a consumer never needs the whole reply resident (DESIGN.md §4.2, §7).
/// </summary>
/// <remarks>
/// <para>
/// The scalar and aggregate callbacks are deliberately <em>synchronous</em>. They run while a
/// <see cref="System.Buffers.ReadOnlySequence{T}"/> borrowed from the input pipe is live, which
/// rules out awaiting inside them; renderers buffer into an
/// <see cref="System.Buffers.IBufferWriter{T}"/> and flush synchronously instead. The one async
/// callback is <see cref="OnStreamedStringAsync"/>, which is invoked outside the parse loop.
/// </para>
/// <para>
/// Aggregates are reported as a balanced <see cref="OnAggregateStart"/> /
/// <see cref="OnAggregateEnd"/> pair, including empty ones. For maps and attributes the reported
/// count is a number of <em>pairs</em>; the elements that follow are key, value, key, value, ….
/// </para>
/// </remarks>
public interface IRespVisitor
{
    /// <summary>Called once before the first event of each top-level reply.</summary>
    void OnReplyStart();

    /// <summary>Called once after the last event of each top-level reply.</summary>
    void OnReplyEnd();

    /// <summary>A non-aggregate value whose payload is fully buffered.</summary>
    void OnScalar(in RespScalar value);

    /// <summary>
    /// Start of an aggregate. <paramref name="count"/> is the declared header count: element count
    /// for arrays/sets/pushes, pair count for maps/attributes.
    /// </summary>
    void OnAggregateStart(RespType type, long count);

    /// <summary>End of the aggregate most recently started.</summary>
    void OnAggregateEnd(RespType type);

    /// <summary>
    /// A bulk string, verbatim string or blob error whose declared length exceeded
    /// <see cref="RespReader.StreamThreshold"/>, so its body is delivered as a bounded
    /// <see cref="PipeReader"/> instead of being buffered.
    /// </summary>
    /// <param name="length">Exact payload length in bytes, excluding any verbatim encoding prefix.</param>
    /// <param name="verbatimEncoding">
    /// The 3-byte encoding hint for <see cref="RespType.VerbatimString"/>, otherwise empty.
    /// </param>
    /// <param name="body">
    /// Forward-only reader over exactly <paramref name="length"/> bytes. The visitor may consume
    /// none, some or all of it; <see cref="RespReader"/> drains whatever is left (plus the trailing
    /// CRLF) so the connection is never left poisoned.
    /// </param>
    ValueTask OnStreamedStringAsync(
        RespType type,
        long length,
        ReadOnlyMemory<byte> verbatimEncoding,
        PipeReader body,
        CancellationToken cancellationToken);
}

/// <summary>
/// A renderer whose output can be shifted right, so a decorator that writes a marker before a reply
/// (such as <c>(push) </c>) keeps the reply's continuation lines aligned under it.
/// </summary>
public interface IIndentedVisitor : IRespVisitor
{
    /// <summary>Columns to indent every line of the next reply by. Applied at OnReplyStart.</summary>
    int BaseIndent { get; set; }
}
