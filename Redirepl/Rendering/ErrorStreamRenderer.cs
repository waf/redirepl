using System.IO.Pipelines;
using Redirepl.Protocol;

namespace Redirepl.Rendering;

/// <summary>
/// Writes a top-level error reply to stderr as its bare message, leaving stdout untouched.
/// </summary>
/// <remarks>
/// This is what redis-cli does when <c>-e</c> is set (verified against redis-cli 8.10.0): the error
/// is not formatted for the selected output mode at all — no <c>(error)</c> prefix, no <c>-D</c>
/// terminator — it is simply the message plus a newline on stderr, and the process exits 1. Without
/// <c>-e</c>, and for errors nested inside an aggregate, the normal renderer handles them.
/// </remarks>
public sealed class ErrorStreamRenderer : IRespVisitor
{
    private readonly OutputSink _stderr;

    public ErrorStreamRenderer(OutputSink stderr)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        _stderr = stderr;
    }

    public void OnReplyStart()
    {
    }

    public void OnReplyEnd() => _stderr.Flush();

    public void OnScalar(in RespScalar value)
    {
        _stderr.Write(value.Payload);
        _stderr.WriteByte((byte)'\n');
    }

    public void OnAggregateStart(RespType type, long count)
    {
    }

    public void OnAggregateEnd(RespType type)
    {
    }

    public async ValueTask OnStreamedStringAsync(
        RespType type,
        long length,
        ReadOnlyMemory<byte> verbatimEncoding,
        PipeReader body,
        CancellationToken cancellationToken)
    {
        await _stderr.CopyFromAsync(body, cancellationToken).ConfigureAwait(false);
        _stderr.WriteByte((byte)'\n');
    }
}
