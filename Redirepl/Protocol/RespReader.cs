using System.Buffers;
using System.Buffers.Text;
using System.IO.Pipelines;

namespace Redirepl.Protocol;

/// <summary>
/// Incremental RESP3 parser over a <see cref="PipeReader"/> (DESIGN.md §4.2).
/// </summary>
/// <remarks>
/// <para>
/// Parsing is a resumable state machine, not a parse-retry loop: the aggregate stack lives across
/// <see cref="PipeReader.ReadAsync"/> calls and <c>consumed</c> only ever advances past frames that
/// have already been handed to the visitor. A 100k-element array is therefore parsed once, not once
/// per network read.
/// </para>
/// <para>
/// Payloads are handed to the visitor as <see cref="ReadOnlySequence{T}"/> slices of the pipe's own
/// buffers, so small values cost no copy and no pooled-buffer lifetime bookkeeping. Payloads longer
/// than <see cref="StreamThreshold"/> are never buffered at all — see
/// <see cref="IRespVisitor.OnStreamedStringAsync"/>.
/// </para>
/// </remarks>
public sealed class RespReader
{
    /// <summary>Payloads larger than this are streamed rather than buffered. 1 MiB, per DESIGN.md §4.2.</summary>
    public const long DefaultStreamThreshold = 1024 * 1024;

    private const int MaxNumericLineLength = 32;

    private readonly PipeReader _input;
    private Frame[] _stack = new Frame[16];
    private int _depth;

    // Set by ParseSync when it stops at a streamable body header.
    private RespType _bodyType;
    private long _bodyLength;
    private byte[]? _bodyVerbatimEncoding;

    public RespReader(PipeReader input, long streamThreshold = DefaultStreamThreshold)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegative(streamThreshold);
        _input = input;
        StreamThreshold = streamThreshold;
    }

    public long StreamThreshold { get; }

    /// <summary>
    /// Reads exactly one top-level reply, pushing it into <paramref name="visitor"/> as it arrives.
    /// </summary>
    /// <returns>
    /// The type of the reply. A leading <see cref="RespType.Attribute"/> frame is reported to the
    /// visitor but is not itself a reply, so parsing continues to the value it decorates.
    /// </returns>
    public async ValueTask<RespType> ReadReplyAsync(IRespVisitor visitor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        _depth = 0;
        visitor.OnReplyStart();

        while (true)
        {
            ReadResult result = await _input.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (result.IsCanceled)
            {
                _input.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                throw new OperationCanceledException(cancellationToken);
            }

            SequencePosition consumed = result.Buffer.Start;
            SequencePosition examined = result.Buffer.End;
            ParseStatus status;
            RespType completedType;
            try
            {
                status = ParseSync(result.Buffer, visitor, ref consumed, ref examined, out completedType);
            }
            catch
            {
                // The pipe contract requires an AdvanceTo for every ReadAsync, even when the parse
                // failed. Protocol errors are fatal for the connection anyway.
                _input.AdvanceTo(consumed, examined);
                throw;
            }

            _input.AdvanceTo(consumed, examined);

            switch (status)
            {
                case ParseStatus.ReplyComplete:
                    visitor.OnReplyEnd();
                    return completedType;

                case ParseStatus.NeedMoreData:
                    if (result.IsCompleted)
                    {
                        throw new RespProtocolException("Connection closed in the middle of a reply.");
                    }

                    break;

                case ParseStatus.StreamBody:
                    (bool replyDone, RespType streamedReplyType) =
                        await StreamBodyAsync(visitor, cancellationToken).ConfigureAwait(false);
                    if (replyDone)
                    {
                        visitor.OnReplyEnd();
                        return streamedReplyType;
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Peeks the type byte of the next frame without consuming it, so the caller can route
    /// out-of-band pushes before dispatching a reply to its renderer.
    /// </summary>
    public async ValueTask<RespType> PeekTypeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            ReadResult result = await _input.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (result.IsCanceled)
            {
                _input.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                throw new OperationCanceledException(cancellationToken);
            }

            if (!result.Buffer.IsEmpty)
            {
                byte prefix = result.Buffer.FirstSpan[0];
                _input.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                return MapPrefix(prefix);
            }

            _input.AdvanceTo(result.Buffer.Start, result.Buffer.End);
            if (result.IsCompleted)
            {
                throw new RespProtocolException("Connection closed while waiting for a reply.");
            }
        }
    }

    /// <summary>
    /// Peeks the next frame's type from bytes already buffered, without waiting for the network.
    /// </summary>
    /// <returns>False when nothing has arrived yet, so the caller can move on.</returns>
    public bool TryPeekType(out RespType type)
    {
        type = default;

        if (!_input.TryRead(out ReadResult result))
        {
            return false;
        }

        var reader = new SequenceReader<byte>(result.Buffer);
        bool available = reader.TryRead(out byte prefix);

        // Nothing is consumed either way. When a frame is there, "examined" stays at the start so a
        // subsequent ReadAsync returns the same bytes instead of waiting for more.
        _input.AdvanceTo(result.Buffer.Start, available ? result.Buffer.Start : result.Buffer.End);

        if (!available)
        {
            return false;
        }

        type = MapPrefix(prefix);
        return true;
    }

    /// <summary>Hands a streamed body to the visitor, then drains its remainder and trailing CRLF.</summary>
    /// <returns>Whether this body completed the top-level reply, and that reply's type.</returns>
    private async ValueTask<(bool ReplyComplete, RespType ReplyType)> StreamBodyAsync(
        IRespVisitor visitor,
        CancellationToken cancellationToken)
    {
        var body = new RespBodyReader(_input, _bodyLength);
        try
        {
            await visitor
                .OnStreamedStringAsync(_bodyType, _bodyLength, _bodyVerbatimEncoding, body, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            await body.FinishAsync(cancellationToken).ConfigureAwait(false);
        }

        await ConsumeCrlfAsync(cancellationToken).ConfigureAwait(false);
        bool complete = CompleteValue(_bodyType, visitor, out RespType completedType);
        return (complete, completedType);
    }

    private async ValueTask ConsumeCrlfAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            ReadResult result = await _input.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (result.IsCanceled)
            {
                _input.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
                throw new OperationCanceledException(cancellationToken);
            }

            if (TryTakeCrlf(result.Buffer, out SequencePosition next))
            {
                _input.AdvanceTo(next, next);
                return;
            }

            _input.AdvanceTo(result.Buffer.Start, result.Buffer.End);
            if (result.IsCompleted)
            {
                throw new RespProtocolException("Connection closed before the CRLF terminating a bulk payload.");
            }
        }
    }

    private static bool TryTakeCrlf(in ReadOnlySequence<byte> buffer, out SequencePosition next)
    {
        if (buffer.Length < 2)
        {
            next = buffer.Start;
            return false;
        }

        Span<byte> pair = stackalloc byte[2];
        buffer.Slice(0, 2).CopyTo(pair);
        if (pair[0] != (byte)'\r' || pair[1] != (byte)'\n')
        {
            throw new RespProtocolException(
                $"Expected CRLF after a bulk payload but found 0x{pair[0]:x2} 0x{pair[1]:x2}.");
        }

        next = buffer.GetPosition(2);
        return true;
    }

    /// <summary>
    /// Parses as many complete frames as the buffer allows, advancing <paramref name="consumed"/>
    /// only past frames already delivered to the visitor.
    /// </summary>
    private ParseStatus ParseSync(
        in ReadOnlySequence<byte> buffer,
        IRespVisitor visitor,
        ref SequencePosition consumed,
        ref SequencePosition examined,
        out RespType completedType)
    {
        completedType = default;
        var reader = new SequenceReader<byte>(buffer);

        while (true)
        {
            if (!reader.TryRead(out byte prefix))
            {
                return ParseStatus.NeedMoreData;
            }

            RespType type = MapPrefix(prefix);
            if (!TryReadLine(ref reader, out ReadOnlySequence<byte> line))
            {
                return ParseStatus.NeedMoreData;
            }

            if (type.IsLengthPrefixed())
            {
                long length = ParseCount(line, type);
                int encodingPrefix = type == RespType.VerbatimString ? 4 : 0;
                if (length < encodingPrefix)
                {
                    throw new RespProtocolException(
                        $"Verbatim string declared {length} bytes, too short for its encoding prefix.");
                }

                if (length - encodingPrefix > StreamThreshold)
                {
                    // The encoding prefix must be read eagerly so the streamed body is pure payload.
                    if (encodingPrefix > 0)
                    {
                        if (reader.Remaining < encodingPrefix)
                        {
                            return ParseStatus.NeedMoreData;
                        }

                        _bodyVerbatimEncoding = ReadVerbatimEncoding(ref reader);
                    }
                    else
                    {
                        _bodyVerbatimEncoding = null;
                    }

                    _bodyType = type;
                    _bodyLength = length - encodingPrefix;
                    consumed = reader.Position;
                    examined = consumed;
                    return ParseStatus.StreamBody;
                }

                if (reader.Remaining < length + 2)
                {
                    return ParseStatus.NeedMoreData;
                }

                ReadOnlySequence<byte> payload = reader.Sequence.Slice(reader.Position, length);
                reader.Advance(length);
                ExpectCrlf(ref reader);

                ReadOnlySequence<byte> encoding = default;
                if (encodingPrefix > 0)
                {
                    encoding = payload.Slice(0, 3);
                    ValidateVerbatimSeparator(payload);
                    payload = payload.Slice(encodingPrefix);
                }

                visitor.OnScalar(new RespScalar(type, payload, verbatimEncoding: encoding));
            }
            else if (type.IsAggregate())
            {
                long count = ParseCount(line, type);
                visitor.OnAggregateStart(type, count);
                long elements = type.IsPairs() ? count * 2 : count;
                if (elements > 0)
                {
                    Push(type, elements);
                    consumed = reader.Position;
                    continue;
                }

                visitor.OnAggregateEnd(type);
            }
            else
            {
                visitor.OnScalar(ParseSimple(type, line));
            }

            consumed = reader.Position;
            if (CompleteValue(type, visitor, out completedType))
            {
                examined = consumed;
                return ParseStatus.ReplyComplete;
            }
        }
    }

    private static RespScalar ParseSimple(RespType type, in ReadOnlySequence<byte> line) => type switch
    {
        RespType.Integer => new RespScalar(type, line, integer: ParseInt64(line)),
        RespType.Boolean => new RespScalar(type, line, boolean: ParseBoolean(line)),
        RespType.Null => line.IsEmpty
            ? new RespScalar(type, line)
            : throw new RespProtocolException("A null ('_') frame must have an empty payload."),
        _ => new RespScalar(type, line),
    };

    /// <summary>
    /// Marks one value at the current nesting level as finished, closing any aggregates it filled.
    /// </summary>
    /// <returns>True when this completes the top-level reply.</returns>
    private bool CompleteValue(RespType type, IRespVisitor visitor, out RespType completedType)
    {
        while (_depth > 0)
        {
            // An attribute supplies information about the part of the reply that immediately
            // follows it, so it never fills a slot in the aggregate containing it — the RESP3
            // spec's own example is a 3-element array holding `:1 :2 |1 … :3` (§Attributes).
            if (type == RespType.Attribute)
            {
                completedType = default;
                return false;
            }

            ref Frame frame = ref _stack[_depth - 1];
            if (--frame.Remaining > 0)
            {
                completedType = default;
                return false;
            }

            _depth--;
            visitor.OnAggregateEnd(frame.Type);
            type = frame.Type;
        }

        completedType = type;

        // An attribute decorates the reply that follows it, so it is not a reply on its own.
        return type != RespType.Attribute;
    }

    private void Push(RespType type, long elements)
    {
        if (_depth == _stack.Length)
        {
            Array.Resize(ref _stack, _stack.Length * 2);
        }

        _stack[_depth++] = new Frame { Type = type, Remaining = elements };
    }

    private static bool TryReadLine(ref SequenceReader<byte> reader, out ReadOnlySequence<byte> line)
    {
        if (!reader.TryReadTo(out line, (byte)'\r', advancePastDelimiter: true))
        {
            return false;
        }

        if (reader.TryRead(out byte lf))
        {
            if (lf != (byte)'\n')
            {
                throw new RespProtocolException($"Expected LF after CR but found 0x{lf:x2}.");
            }

            return true;
        }

        // The CR is buffered but the LF is not yet — rewind so the line is re-read intact.
        reader.Rewind(line.Length + 1);
        line = default;
        return false;
    }

    private static void ExpectCrlf(ref SequenceReader<byte> reader)
    {
        if (!reader.TryRead(out byte cr) || !reader.TryRead(out byte lf) || cr != (byte)'\r' || lf != (byte)'\n')
        {
            throw new RespProtocolException("Expected CRLF terminating a bulk payload.");
        }
    }

    private static byte[] ReadVerbatimEncoding(ref SequenceReader<byte> reader)
    {
        Span<byte> prefix = stackalloc byte[4];
        if (!reader.TryCopyTo(prefix))
        {
            throw new RespProtocolException("Truncated verbatim string encoding prefix.");
        }

        reader.Advance(4);
        if (prefix[3] != (byte)':')
        {
            throw new RespProtocolException(
                "A verbatim string must begin with a 3-character encoding followed by ':'.");
        }

        return prefix[..3].ToArray();
    }

    private static void ValidateVerbatimSeparator(in ReadOnlySequence<byte> payload)
    {
        if (payload.Slice(3, 1).FirstSpan[0] != (byte)':')
        {
            throw new RespProtocolException(
                "A verbatim string must begin with a 3-character encoding followed by ':'.");
        }
    }

    private static long ParseCount(in ReadOnlySequence<byte> line, RespType type)
    {
        if (line.Length == 1 && line.FirstSpan[0] == (byte)'?')
        {
            throw new RespProtocolException(
                $"Streamed (unbounded '?') {type} frames are not supported; redirepl expects a declared length.");
        }

        long value = ParseInt64(line);
        if (value < 0)
        {
            // RESP2's $-1 / *-1 nulls. A RESP3 server sends '_' instead (DESIGN.md D2).
            throw new RespProtocolException(
                $"Received a legacy RESP2 null ({(char)type.WireByte()}{value}); redirepl speaks RESP3 only.");
        }

        return value;
    }

    private static long ParseInt64(in ReadOnlySequence<byte> line)
    {
        if (line.Length > MaxNumericLineLength)
        {
            throw new RespProtocolException($"Numeric RESP field is implausibly long ({line.Length} bytes).");
        }

        if (line.IsSingleSegment)
        {
            return ParseInt64(line.FirstSpan);
        }

        Span<byte> scratch = stackalloc byte[MaxNumericLineLength];
        line.CopyTo(scratch);
        return ParseInt64(scratch[..(int)line.Length]);
    }

    private static long ParseInt64(ReadOnlySpan<byte> span)
    {
        if (!Utf8Parser.TryParse(span, out long value, out int consumed) || consumed != span.Length)
        {
            throw new RespProtocolException("Malformed integer in a RESP frame.");
        }

        return value;
    }

    private static bool ParseBoolean(in ReadOnlySequence<byte> line)
    {
        if (line.Length == 1)
        {
            byte b = line.FirstSpan[0];
            if (b == (byte)'t')
            {
                return true;
            }

            if (b == (byte)'f')
            {
                return false;
            }
        }

        throw new RespProtocolException("A boolean ('#') frame must be '#t' or '#f'.");
    }

    internal static RespType MapPrefix(byte prefix) => prefix switch
    {
        (byte)'+' => RespType.SimpleString,
        (byte)'-' => RespType.SimpleError,
        (byte)':' => RespType.Integer,
        (byte)'$' => RespType.BulkString,
        (byte)'*' => RespType.Array,
        (byte)'_' => RespType.Null,
        (byte)'#' => RespType.Boolean,
        (byte)',' => RespType.Double,
        (byte)'(' => RespType.BigNumber,
        (byte)'!' => RespType.BulkError,
        (byte)'=' => RespType.VerbatimString,
        (byte)'%' => RespType.Map,
        (byte)'|' => RespType.Attribute,
        (byte)'~' => RespType.Set,
        (byte)'>' => RespType.Push,
        _ => throw new RespProtocolException(
            $"Unknown RESP type byte 0x{prefix:x2}" +
            (prefix is >= 0x20 and < 0x7f ? $" ('{(char)prefix}')." : ".")),
    };

    private enum ParseStatus
    {
        /// <summary>A whole top-level reply was delivered to the visitor.</summary>
        ReplyComplete,

        /// <summary>The buffer ran out mid-frame; read more and call again.</summary>
        NeedMoreData,

        /// <summary>Stopped on an oversized bulk header; its body must be streamed.</summary>
        StreamBody,
    }

    private struct Frame
    {
        public RespType Type;

        /// <summary>Elements (not pairs) still outstanding at this level.</summary>
        public long Remaining;
    }
}
