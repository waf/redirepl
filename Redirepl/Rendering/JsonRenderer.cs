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
/// <item>attributes are skipped as the out-of-band metadata they are (see
/// <see cref="AttributeSkippingRenderer"/>), where redis-cli aborts the connection with a protocol
/// error. Emitting them would put two documents on one line.</item>
/// </list>
/// </remarks>
public sealed class JsonRenderer : AttributeSkippingRenderer
{
    private readonly OutputSink _sink;
    private readonly bool _quotedAscii;

    public JsonRenderer(OutputSink sink, bool quotedAscii)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _quotedAscii = quotedAscii;
    }

    public override void OnReplyEnd() => _sink.WriteByte((byte)'\n');

    private protected override void BeginElement()
    {
        if (Depth == 0)
        {
            return;
        }

        // A comma opens each pair; the colon is written once the key is complete.
        bool betweenPairs = Top.Type.IsPairs() && (Top.Index & 1) != 0;
        if (Top.Index > 0 && !betweenPairs)
        {
            _sink.WriteByte((byte)',');
        }
    }

    private protected override void WriteAggregateStart(RespType type, long count) =>
        _sink.WriteByte(type.IsPairs() ? (byte)'{' : (byte)'[');

    private protected override void WriteAggregateEnd(RespType type) =>
        _sink.WriteByte(type.IsPairs() ? (byte)'}' : (byte)']');

    private protected override void AdvanceIndex()
    {
        bool wasKey = IsKey();
        base.AdvanceIndex();

        if (wasKey)
        {
            _sink.WriteByte((byte)':');
        }
    }

    private protected override void WriteScalar(in RespScalar value)
    {
        bool asKey = IsKey();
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

    private protected override async ValueTask WriteStreamedAsync(
        RespType type,
        PipeReader body,
        CancellationToken cancellationToken)
    {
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
    }

    /// <summary>True when the element about to be written is an object key rather than a value.</summary>
    private bool IsKey() => Depth > 0 && Top.Type.IsPairs() && (Top.Index & 1) == 0;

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
}
