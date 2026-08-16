using System.IO.Pipelines;
using Redirepl.Protocol;

namespace Redirepl.Rendering;

/// <summary>
/// The <c>--csv</c> format: one comma-separated line per reply (DESIGN.md §7.3).
/// </summary>
/// <remarks>
/// <para>
/// Aggregates are flattened rather than nested — a map contributes <c>key,value,key,value</c> and
/// nested arrays simply run together — so <c>ZRANGE … WITHSCORES</c> under RESP3 produces
/// <c>"m1",1.5,"m2",2</c>, matching redis-cli byte for byte.
/// </para>
/// <para>
/// Note that the comma belongs to the <em>sibling</em> boundary, not to whether an element printed
/// anything: an empty nested array between two values still yields <c>1,,2</c>, as it does in
/// redis-cli. Strings are quoted with the <c>sdscatrepr</c> escape, so the output is printable
/// ASCII whatever the value's bytes were.
/// </para>
/// <para>
/// Attributes are skipped — see <see cref="AttributeSkippingRenderer"/>. redis-cli aborts the
/// connection rather than rendering them at all.
/// </para>
/// </remarks>
public sealed class CsvRenderer : AttributeSkippingRenderer
{
    private readonly OutputSink _sink;

    public CsvRenderer(OutputSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
    }

    public override void OnReplyEnd() => _sink.WriteByte((byte)'\n');

    private protected override void BeginElement()
    {
        if (Depth > 0 && Top.Index > 0)
        {
            _sink.WriteByte((byte)',');
        }
    }

    private protected override void WriteScalar(in RespScalar value)
    {
        switch (value.Type)
        {
            case RespType.SimpleString:
            case RespType.BulkString:
            case RespType.VerbatimString:
                RedisRepr.WriteQuoted(_sink, value.Payload);
                break;

            case RespType.SimpleError:
            case RespType.BulkError:
                _sink.Write("ERROR,"u8);
                RedisRepr.WriteQuoted(_sink, value.Payload);
                break;

            case RespType.Boolean:
                _sink.Write(value.Boolean ? "true"u8 : "false"u8);
                break;

            case RespType.Null:
                _sink.Write("NULL"u8);
                break;

            default:
                // Integers, doubles and big numbers are already the exact digits the server sent.
                _sink.Write(value.Payload);
                break;
        }
    }

    private protected override async ValueTask WriteStreamedAsync(
        RespType type,
        PipeReader body,
        CancellationToken cancellationToken)
    {
        if (type == RespType.BulkError)
        {
            _sink.Write("ERROR,"u8);
        }

        _sink.WriteByte((byte)'"');

        while (true)
        {
            ReadResult result = await body.ReadAsync(cancellationToken).ConfigureAwait(false);
            foreach (ReadOnlyMemory<byte> segment in result.Buffer)
            {
                RedisRepr.WriteEscaped(_sink, segment.Span);
            }

            body.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
            {
                break;
            }
        }

        _sink.WriteByte((byte)'"');
    }
}
