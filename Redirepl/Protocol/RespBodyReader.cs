using System.Buffers;
using System.IO.Pipelines;

namespace Redirepl.Protocol;

/// <summary>
/// A <see cref="PipeReader"/> exposing exactly N bytes sliced out of the connection's input pipe —
/// the mechanism that lets a 500 MB <c>GET</c> render or copy with peak memory of one pipe segment
/// (DESIGN.md §4.2).
/// </summary>
/// <remarks>
/// Buffers are handed out by reference from the parent reader, so consuming a body costs no copy.
/// This is a single-consumer, forward-only view: while it is live the parent pipe must not be read
/// by anyone else. <see cref="RespReader"/> guarantees that, and calls <see cref="FinishAsync"/>
/// afterwards to discard anything the consumer left behind.
/// </remarks>
public sealed class RespBodyReader : PipeReader
{
    private readonly PipeReader _inner;
    private ReadOnlySequence<byte> _current;
    private long _remaining;
    private bool _hasOutstandingRead;
    private bool _borrowedFromInner;
    private bool _finished;

    internal RespBodyReader(PipeReader inner, long length)
    {
        _inner = inner;
        _remaining = length;
    }

    /// <summary>Payload bytes not yet consumed by the caller.</summary>
    public long Remaining => _remaining;

    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfFinished();
        if (_hasOutstandingRead)
        {
            throw new InvalidOperationException(
                "ReadAsync was called before AdvanceTo completed the previous read.");
        }

        if (_remaining == 0)
        {
            _current = default;
            _hasOutstandingRead = true;
            _borrowedFromInner = false;
            return new ValueTask<ReadResult>(new ReadResult(default, isCanceled: false, isCompleted: true));
        }

        return ReadCoreAsync(cancellationToken);
    }

    private async ValueTask<ReadResult> ReadCoreAsync(CancellationToken cancellationToken)
    {
        ReadResult result = await _inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (result.IsCanceled)
        {
            _inner.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
            return new ReadResult(default, isCanceled: true, isCompleted: false);
        }

        ReadOnlySequence<byte> buffer = result.Buffer;
        if (buffer.Length > _remaining)
        {
            buffer = buffer.Slice(0, _remaining);
        }
        else if (result.IsCompleted && buffer.Length < _remaining)
        {
            _inner.AdvanceTo(result.Buffer.Start, result.Buffer.End);
            throw new RespProtocolException(
                $"Connection closed with {_remaining - buffer.Length} bytes of a bulk payload outstanding.");
        }

        _current = buffer;
        _hasOutstandingRead = true;
        _borrowedFromInner = true;
        return new ReadResult(buffer, isCanceled: false, isCompleted: buffer.Length == _remaining);
    }

    public override bool TryRead(out ReadResult result)
    {
        ThrowIfFinished();
        if (_remaining == 0)
        {
            _current = default;
            _hasOutstandingRead = true;
            _borrowedFromInner = false;
            result = new ReadResult(default, isCanceled: false, isCompleted: true);
            return true;
        }

        if (!_inner.TryRead(out ReadResult inner))
        {
            result = default;
            return false;
        }

        ReadOnlySequence<byte> buffer = inner.Buffer;
        if (buffer.Length > _remaining)
        {
            buffer = buffer.Slice(0, _remaining);
        }

        _current = buffer;
        _hasOutstandingRead = true;
        _borrowedFromInner = true;
        result = new ReadResult(buffer, inner.IsCanceled, buffer.Length == _remaining);
        return true;
    }

    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        if (!_hasOutstandingRead)
        {
            throw new InvalidOperationException("AdvanceTo was called without a preceding ReadAsync.");
        }

        _hasOutstandingRead = false;
        if (!_borrowedFromInner)
        {
            return;
        }

        _borrowedFromInner = false;
        _remaining -= _current.Slice(_current.Start, consumed).Length;
        _inner.AdvanceTo(consumed, examined);
    }

    public override void CancelPendingRead() => _inner.CancelPendingRead();

    /// <summary>
    /// Signals that the consumer is done. Any unread payload is discarded by
    /// <see cref="FinishAsync"/>; the parent pipe is deliberately left open.
    /// </summary>
    public override void Complete(Exception? exception = null)
    {
        // Intentionally does not complete the parent pipe — the connection outlives this body.
    }

    /// <summary>
    /// Discards any payload the consumer did not read, leaving the parent pipe positioned on the
    /// body's trailing CRLF.
    /// </summary>
    internal async ValueTask FinishAsync(CancellationToken cancellationToken)
    {
        if (_finished)
        {
            return;
        }

        // Be forgiving if the consumer abandoned a read without advancing: the parent pipe would
        // otherwise refuse the next ReadAsync.
        if (_hasOutstandingRead)
        {
            _hasOutstandingRead = false;
            if (_borrowedFromInner)
            {
                _borrowedFromInner = false;
                _inner.AdvanceTo(_current.Start, _current.Start);
            }
        }

        while (_remaining > 0)
        {
            ReadResult result = await _inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (result.IsCanceled)
            {
                _inner.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                throw new OperationCanceledException(cancellationToken);
            }

            ReadOnlySequence<byte> buffer = result.Buffer;
            long take = Math.Min(buffer.Length, _remaining);
            _inner.AdvanceTo(buffer.GetPosition(take), buffer.End);
            _remaining -= take;

            if (take == 0 && result.IsCompleted)
            {
                throw new RespProtocolException(
                    $"Connection closed with {_remaining} bytes of a bulk payload outstanding.");
            }
        }

        _finished = true;
        _current = default;
    }

    private void ThrowIfFinished()
    {
        if (_finished)
        {
            throw new InvalidOperationException("This reply body has already been consumed.");
        }
    }
}
