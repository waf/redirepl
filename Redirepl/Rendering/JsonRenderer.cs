using System.Buffers;
using System.IO.Pipelines;
using Redirepl.Protocol;

namespace Redirepl.Rendering;

/// <summary>
/// The <c>--json</c> and <c>--quoted-json</c> formats: one JSON document per reply
/// (DESIGN.md §7.3).
/// </summary>
/// <remarks>
/// <para>
/// Maps become objects (non-string keys are stringified, as in redis-cli), arrays/sets/pushes
/// become arrays, nulls become <c>null</c>, integers and doubles are copied through as numbers,
/// and strings — simple, bulk or verbatim — become JSON strings.
/// </para>
/// <para>
/// redirepl guarantees something redis-cli does not: <b>every reply produces exactly one valid JSON
/// document</b>. That rule is what settles the four places redis-cli's JSON output breaks down,
/// each of which is a deliberate, documented deviation:
/// </para>
/// <list type="bullet">
/// <item>errors render as <c>{"error":"…"}</c>, not redis-cli's bare <c>error:"…"</c>;</item>
/// <item>non-finite doubles render as strings (<see cref="JsonRepr.IsJsonNumber"/>);</item>
/// <item>big numbers render as strings, where redis-cli prints <c>Unknown reply type: 13</c>;</item>
/// <item>attributes are skipped as the out-of-band metadata they are, where redis-cli aborts the
/// connection with a protocol error. Emitting them would put two documents on one line.</item>
/// </list>
/// </remarks>
public sealed class JsonRenderer : IRespVisitor
{
    private readonly OutputSink _sink;
    private readonly bool _quotedAscii;

    private Frame[] _stack = new Frame[16];
    private int _depth;

    /// <summary>Depth at which an attribute started, or -1 when not inside one.</summary>
    private int _skipDepth = -1;

    public JsonRenderer(OutputSink sink, bool quotedAscii)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _quotedAscii = quotedAscii;
    }

    public void OnReplyStart()
    {
        _depth = 0;
        _skipDepth = -1;
    }

    public void OnReplyEnd() => _sink.WriteByte((byte)'\n');

    public void OnScalar(in RespScalar value)
    {
        if (Skipping())
        {
            return;
        }

        BeginElement();
        WriteScalar(value, IsKey());
        AdvanceIndex();
    }

    public void OnAggregateStart(RespType type, long count)
    {
        if (Skipping())
        {
            PushFrame(type);
            return;
        }

        if (type == RespType.Attribute)
        {
            // Out-of-band metadata: swallow it whole, including nested frames, so the reply it
            // decorates is still the only document on the line.
            _skipDepth = _depth;
            PushFrame(type);
            return;
        }

        BeginElement();
        _sink.WriteByte(type.IsPairs() ? (byte)'{' : (byte)'[');
        PushFrame(type);
    }

    public void OnAggregateEnd(RespType type)
    {
        _depth--;

        if (_skipDepth >= 0)
        {
            // An attribute contributes nothing to the document, so it must not consume an element
            // slot in its parent either — otherwise a leading attribute would emit a stray comma.
            if (_depth == _skipDepth)
            {
                _skipDepth = -1;
            }

            return;
        }

        _sink.WriteByte(type.IsPairs() ? (byte)'}' : (byte)']');
        AdvanceIndex();
    }

    public async ValueTask OnStreamedStringAsync(
        RespType type,
        long length,
        ReadOnlyMemory<byte> verbatimEncoding,
        PipeReader body,
        CancellationToken cancellationToken)
    {
        if (Skipping())
        {
            return;
        }

        BeginElement();

        bool isError = type == RespType.BulkError;
        if (isError)
        {
            _sink.Write("{\"error\":"u8);
        }

        _sink.WriteByte((byte)'"');

        while (true)
        {
            ReadResult result = await body.ReadAsync(cancellationToken).ConfigureAwait(false);
            foreach (ReadOnlyMemory<byte> segment in result.Buffer)
            {
                JsonRepr.Write(_sink, segment.Span, _quotedAscii);
            }

            body.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
            {
                break;
            }
        }

        _sink.WriteByte((byte)'"');
        if (isError)
        {
            _sink.WriteByte((byte)'}');
        }

        AdvanceIndex();
    }

    private void WriteScalar(in RespScalar value, bool asKey)
    {
        switch (value.Type)
        {
            case RespType.SimpleString:
            case RespType.BulkString:
            case RespType.VerbatimString:
                JsonRepr.WriteQuoted(_sink, value.Payload, _quotedAscii);
                break;

            case RespType.SimpleError:
            case RespType.BulkError:
                _sink.Write("{\"error\":"u8);
                JsonRepr.WriteQuoted(_sink, value.Payload, _quotedAscii);
                _sink.WriteByte((byte)'}');
                break;

            case RespType.Integer:
                WriteNumeric(value.Payload, quote: asKey);
                break;

            case RespType.Double:
                WriteNumeric(value.Payload, quote: asKey || !JsonRepr.IsJsonNumber(value.Payload));
                break;

            case RespType.BigNumber:
                // A string, per DESIGN.md §7.3: the digit count routinely exceeds what a JSON
                // consumer's number type can hold, and the point of a big number is the exact value.
                WriteNumeric(value.Payload, quote: true);
                break;

            case RespType.Boolean:
                WriteLiteral(value.Boolean ? "true"u8 : "false"u8, asKey);
                break;

            default:
                WriteLiteral("null"u8, asKey);
                break;
        }
    }

    /// <summary>Writes wire-format digits, which never need escaping, optionally quoted.</summary>
    private void WriteNumeric(in ReadOnlySequence<byte> payload, bool quote)
    {
        if (quote)
        {
            _sink.WriteByte((byte)'"');
        }

        _sink.Write(payload);

        if (quote)
        {
            _sink.WriteByte((byte)'"');
        }
    }

    /// <summary>
    /// Writes a bare JSON literal, quoting it when it is an object key — keys must be strings even
    /// when the server sent a non-string, which is how redis-cli stringifies them too.
    /// </summary>
    private void WriteLiteral(ReadOnlySpan<byte> literal, bool asKey)
    {
        if (asKey)
        {
            _sink.WriteByte((byte)'"');
        }

        _sink.Write(literal);

        if (asKey)
        {
            _sink.WriteByte((byte)'"');
        }
    }

    private bool Skipping() => _skipDepth >= 0;

    /// <summary>True when the next element is an object key rather than a value.</summary>
    private bool IsKey() =>
        _depth > 0 && _stack[_depth - 1].Type.IsPairs() && (_stack[_depth - 1].Index & 1) == 0;

    private void BeginElement()
    {
        if (_depth == 0)
        {
            return;
        }

        ref Frame frame = ref _stack[_depth - 1];
        if (frame.Type.IsPairs())
        {
            // A comma opens each pair; the colon is written once the key is complete.
            if ((frame.Index & 1) == 0 && frame.Index > 0)
            {
                _sink.WriteByte((byte)',');
            }

            return;
        }

        if (frame.Index > 0)
        {
            _sink.WriteByte((byte)',');
        }
    }

    private void AdvanceIndex()
    {
        if (_depth == 0)
        {
            return;
        }

        ref Frame frame = ref _stack[_depth - 1];
        frame.Index++;

        if (!Skipping() && frame.Type.IsPairs() && (frame.Index & 1) == 1)
        {
            _sink.WriteByte((byte)':');
        }
    }

    private void PushFrame(RespType type)
    {
        if (_depth == _stack.Length)
        {
            Array.Resize(ref _stack, _stack.Length * 2);
        }

        _stack[_depth++] = new Frame { Type = type, Index = 0 };
    }

    private struct Frame
    {
        public RespType Type;
        public long Index;
    }
}
