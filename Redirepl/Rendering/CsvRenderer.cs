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
/// Attributes are skipped, as in <see cref="JsonRenderer"/>: they are metadata about the reply, not
/// fields of it, and redis-cli aborts the connection rather than rendering them at all.
/// </para>
/// </remarks>
public sealed class CsvRenderer : IRespVisitor
{
    private readonly OutputSink _sink;

    /// <summary>Element count written so far at each depth; only the sibling boundary matters here.</summary>
    private long[] _indexes = new long[16];
    private int _depth;
    private int _skipDepth = -1;

    public CsvRenderer(OutputSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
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

        AdvanceIndex();
    }

    public void OnAggregateStart(RespType type, long count)
    {
        if (Skipping())
        {
            PushFrame();
            return;
        }

        if (type == RespType.Attribute)
        {
            _skipDepth = _depth;
            PushFrame();
            return;
        }

        BeginElement();
        PushFrame();
    }

    public void OnAggregateEnd(RespType type)
    {
        _depth--;

        if (_skipDepth >= 0)
        {
            if (_depth == _skipDepth)
            {
                _skipDepth = -1;
            }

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
        if (Skipping())
        {
            return;
        }

        BeginElement();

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
        AdvanceIndex();
    }

    private bool Skipping() => _skipDepth >= 0;

    private void BeginElement()
    {
        if (_depth > 0 && _indexes[_depth - 1] > 0)
        {
            _sink.WriteByte((byte)',');
        }
    }

    private void AdvanceIndex()
    {
        if (_depth > 0)
        {
            _indexes[_depth - 1]++;
        }
    }

    private void PushFrame()
    {
        if (_depth == _indexes.Length)
        {
            Array.Resize(ref _indexes, _indexes.Length * 2);
        }

        _indexes[_depth++] = 0;
    }
}
