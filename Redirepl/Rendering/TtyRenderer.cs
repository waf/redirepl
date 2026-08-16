using System.Buffers;
using System.IO.Pipelines;
using Redirepl.Protocol;

namespace Redirepl.Rendering;

/// <summary>
/// The human-readable output format, matching redis-cli byte for byte (DESIGN.md §7.1).
/// </summary>
/// <remarks>
/// <para>
/// Layout rules, all verified against redis-cli 8.10.0:
/// </para>
/// <list type="bullet">
/// <item>index column width is the digit count of the aggregate's declared count (pairs, for maps);</item>
/// <item>a nested aggregate continues on the same line as its own index, so element 1 gets no prefix;</item>
/// <item>later lines are indented by the parent's prefix plus <c>idxlen + 2</c>;</item>
/// <item>a map value that renders across several lines is pushed onto its own line, indented — see
/// <see cref="ResolveDeferredAggregate"/>.</item>
/// </list>
/// <para>
/// Three frame types redis-cli's hiredis rejects outright with a protocol error — big numbers
/// (<c>(</c>), blob errors (<c>!</c>) and attributes (<c>|</c>) — are rendered here instead, as
/// called out in DESIGN.md §7.1.
/// </para>
/// </remarks>
public sealed class TtyRenderer : IIndentedVisitor
{
    private static ReadOnlySpan<byte> DimOn => "\u001b[2m"u8;
    private static ReadOnlySpan<byte> DimOff => "\u001b[0m"u8;

    private readonly OutputSink _sink;
    private readonly bool _colors;

    private Frame[] _stack = new Frame[16];
    private int _depth;
    private int _prefixLen;
    private bool _pendingEol;

    // Deferred decision for a map value: is it one line (stays after "=> ") or several (own line)?
    private bool _deferring;
    private int _deferOutermostFrame = -1;
    private bool _nextFrameUsesPrefix;

    public TtyRenderer(OutputSink sink, bool colors)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _colors = colors;
    }

    /// <inheritdoc />
    public int BaseIndent { get; set; }

    public void OnReplyStart()
    {
        _depth = 0;
        _prefixLen = BaseIndent;
        _pendingEol = false;
        _deferring = false;
        _deferOutermostFrame = -1;
        _nextFrameUsesPrefix = false;
    }

    public void OnReplyEnd() => FlushEol();

    public void OnScalar(in RespScalar value)
    {
        if (_deferring)
        {
            ResolveDeferredScalar(IsMultiLineScalar(value));
        }

        BeginElement();
        WriteScalar(value);
        _pendingEol = true;
        AdvanceIndex();
    }

    public void OnAggregateStart(RespType type, long count)
    {
        if (_deferring)
        {
            // A single-element array or set might still collapse onto one line, so keep deferring
            // into it; anything else can be decided now.
            if (count != 1 || type.IsPairs())
            {
                ResolveDeferredAggregate(count >= 2);
            }
        }

        BeginElement();

        if (type == RespType.Attribute && _colors)
        {
            _sink.Write(DimOn);
        }

        if (type == RespType.Attribute)
        {
            _sink.Write("(attribute) "u8);
        }

        if (count == 0)
        {
            _sink.Write(EmptyMarker(type));
            _pendingEol = true;
        }

        PushFrame(type, count);
    }

    public void OnAggregateEnd(RespType type)
    {
        PopFrame();

        if (type == RespType.Attribute)
        {
            if (_colors)
            {
                _sink.Write(DimOff);
            }

            // An attribute describes the value that follows rather than being one, so it does not
            // consume an index in the aggregate containing it: the decorated element keeps the
            // number, and the attribute line simply shares it.
            return;
        }

        AdvanceIndex();
    }

    public async ValueTask OnStreamedStringAsync(
        RespType type,
        long length,
        ReadOnlyMemory<byte> verbatimEncoding,
        PipeReader body,
        CancellationToken cancellationToken)
    {
        if (_deferring)
        {
            // The payload has not been seen yet, so assume a verbatim string is multi-line and a
            // (quoted, escaped) bulk string is not.
            ResolveDeferredScalar(type == RespType.VerbatimString);
        }

        BeginElement();

        bool quoted = type is RespType.BulkString;
        if (type == RespType.BulkError)
        {
            _sink.Write("(error) "u8);
        }

        if (quoted)
        {
            _sink.WriteByte((byte)'"');
        }

        while (true)
        {
            ReadResult result = await body.ReadAsync(cancellationToken).ConfigureAwait(false);
            foreach (ReadOnlyMemory<byte> segment in result.Buffer)
            {
                if (quoted)
                {
                    RedisRepr.WriteEscaped(_sink, segment.Span);
                }
                else
                {
                    _sink.Write(segment.Span);
                }
            }

            body.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
            {
                break;
            }
        }

        if (quoted)
        {
            _sink.WriteByte((byte)'"');
        }

        _pendingEol = true;
        AdvanceIndex();
    }

    private void WriteScalar(in RespScalar value)
    {
        switch (value.Type)
        {
            case RespType.SimpleString:
                _sink.Write(value.Payload);
                break;

            case RespType.SimpleError:
            case RespType.BulkError:
                _sink.Write("(error) "u8);
                _sink.Write(value.Payload);
                break;

            case RespType.Integer:
                _sink.Write("(integer) "u8);
                _sink.Write(value.Payload);
                break;

            case RespType.Double:
                _sink.Write("(double) "u8);
                _sink.Write(value.Payload);
                break;

            case RespType.BigNumber:
                _sink.Write("(big number) "u8);
                _sink.Write(value.Payload);
                break;

            case RespType.Boolean:
                _sink.Write(value.Boolean ? "(true)"u8 : "(false)"u8);
                break;

            case RespType.Null:
                _sink.Write("(nil)"u8);
                break;

            case RespType.VerbatimString:
                // Printed raw and unquoted — this is what makes INFO readable under RESP3.
                _sink.Write(value.Payload);
                break;

            default:
                RedisRepr.WriteQuoted(_sink, value.Payload);
                break;
        }
    }

    /// <summary>Emits the index column for the next element of the innermost aggregate.</summary>
    private void BeginElement()
    {
        if (_depth == 0)
        {
            // At the top level there is no index to write, but an attribute may have just been
            // rendered, in which case the reply it decorates starts on a fresh line.
            FlushEol();
            return;
        }

        ref Frame frame = ref _stack[_depth - 1];
        if (frame.Type.IsPairs() && (frame.Index & 1) == 1)
        {
            // A map value follows the " => " written by AdvanceTo; it gets no index of its own.
            return;
        }

        FlushEol();

        if (frame.Index != 0 || frame.FirstUsesPrefix)
        {
            _sink.WriteSpaces(frame.ParentPrefixLen);
        }

        long humanIndex = frame.Type.IsPairs() ? (frame.Index >> 1) + 1 : frame.Index + 1;
        WritePaddedIndex(humanIndex, frame.IdxLen);
        _sink.WriteByte(Separator(frame.Type));
        _sink.WriteByte((byte)' ');
    }

    /// <summary>Records that an element finished, and opens a map value when a key just closed.</summary>
    private void AdvanceIndex()
    {
        if (_depth == 0)
        {
            return;
        }

        ref Frame frame = ref _stack[_depth - 1];
        frame.Index++;

        if (frame.Type.IsPairs() && (frame.Index & 1) == 1)
        {
            _pendingEol = false;
            _sink.Write(" => "u8);
            _deferring = true;
            _deferOutermostFrame = -1;
        }
    }

    private void ResolveDeferredScalar(bool ownLine)
    {
        _deferring = false;
        _deferOutermostFrame = -1;
        if (ownLine)
        {
            _sink.WriteByte((byte)'\n');
            _sink.WriteSpaces(_prefixLen);
        }
    }

    private void ResolveDeferredAggregate(bool ownLine)
    {
        _deferring = false;
        if (ownLine)
        {
            _sink.WriteByte((byte)'\n');
            if (_deferOutermostFrame >= 0)
            {
                // The decision belongs to the outermost aggregate we deferred through, so that a
                // chain like {k: [[1,2]]} indents at the outer level.
                _stack[_deferOutermostFrame].FirstUsesPrefix = true;
            }
            else
            {
                _nextFrameUsesPrefix = true;
            }
        }

        _deferOutermostFrame = -1;
    }

    private void PushFrame(RespType type, long count)
    {
        if (_depth == _stack.Length)
        {
            Array.Resize(ref _stack, _stack.Length * 2);
        }

        if (_deferring && _deferOutermostFrame < 0)
        {
            _deferOutermostFrame = _depth;
        }

        int idxLen = count <= 0 ? 1 : Digits(count);
        _stack[_depth] = new Frame
        {
            Type = type,
            Index = 0,
            IdxLen = idxLen,
            ParentPrefixLen = _prefixLen,
            FirstUsesPrefix = _nextFrameUsesPrefix,
        };

        _nextFrameUsesPrefix = false;
        _depth++;
        _prefixLen += idxLen + 2;
    }

    private void PopFrame()
    {
        _depth--;
        _prefixLen = _stack[_depth].ParentPrefixLen;
    }

    private void FlushEol()
    {
        if (_pendingEol)
        {
            _sink.WriteByte((byte)'\n');
            _pendingEol = false;
        }
    }

    private void WritePaddedIndex(long value, int width)
    {
        int digits = Digits(value);
        _sink.WriteSpaces(Math.Max(0, width - digits));
        _sink.WriteInt64(value);
    }

    private static bool IsMultiLineScalar(in RespScalar value)
    {
        if (value.Type != RespType.VerbatimString)
        {
            // Every other scalar renders on exactly one line: bulk strings are escaped, so their
            // newlines become "\n" rather than real line breaks.
            return false;
        }

        return value.Payload.PositionOf((byte)'\n') is not null;
    }

    private static int Digits(long value)
    {
        int digits = 0;
        do
        {
            digits++;
            value /= 10;
        }
        while (value > 0);

        return digits;
    }

    private static byte Separator(RespType type) => type switch
    {
        RespType.Set => (byte)'~',
        RespType.Map or RespType.Attribute => (byte)'#',
        _ => (byte)')',
    };

    private static ReadOnlySpan<byte> EmptyMarker(RespType type) => type switch
    {
        RespType.Map or RespType.Attribute => "(empty hash)"u8,
        RespType.Set => "(empty set)"u8,
        _ => "(empty array)"u8,
    };

    private struct Frame
    {
        public RespType Type;

        /// <summary>Element index within this aggregate; for maps, keys are even and values odd.</summary>
        public long Index;

        /// <summary>Width of the index column.</summary>
        public int IdxLen;

        /// <summary>Indent used for this aggregate's index lines — the parent's prefix.</summary>
        public int ParentPrefixLen;

        /// <summary>Set when element 1 starts on a fresh line instead of continuing after "=> ".</summary>
        public bool FirstUsesPrefix;
    }
}
