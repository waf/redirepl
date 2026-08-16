using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace Redirepl.Protocol;

/// <summary>
/// A fully materialised reply (DESIGN.md §5). Full wire fidelity is preserved — simple vs bulk
/// string, verbatim encoding prefix, simple vs blob error — because rendering depends on it.
/// </summary>
/// <remarks>
/// This is the convenience model for the <em>small</em> replies redirepl consumes itself (HELLO,
/// later COMMAND DOCS). The rendering path never builds one: it consumes
/// <see cref="IRespVisitor"/> events directly so a huge reply is never resident. Because nothing
/// here is pooled, the type is not <see cref="IDisposable"/>; <see cref="RespValueBuilder"/>
/// enforces a size cap instead.
/// </remarks>
public sealed class RespValue
{
    public RespType Type { get; init; }

    /// <summary>Payload bytes for scalars: string/error text, or the raw digits of a number.</summary>
    public ReadOnlyMemory<byte> Bytes { get; init; }

    public long Integer { get; init; }

    public bool Boolean { get; init; }

    /// <summary>The <c>txt</c>/<c>mkd</c> encoding of a verbatim string; null for other types.</summary>
    public string? VerbatimEncoding { get; init; }

    /// <summary>Elements of an aggregate; maps and attributes store key, value, key, value, ….</summary>
    public RespValue[]? Items { get; init; }

    /// <summary>Out-of-band <c>|</c> metadata that decorated this reply, if any.</summary>
    public RespValue? Attributes { get; set; }

    public bool IsError => Type.IsError();

    public string Text => Encoding.UTF8.GetString(Bytes.Span);

    public double AsDouble => Type switch
    {
        RespType.Double or RespType.BigNumber or RespType.BulkString or RespType.SimpleString =>
            Utf8Parser.TryParse(Bytes.Span, out double value, out _)
                ? value
                : throw new RespProtocolException($"Reply is not a number: {Text}"),
        RespType.Integer => Integer,
        _ => throw new RespProtocolException($"Reply of type {Type} is not a number."),
    };

    /// <summary>Looks up a value in a map reply by its UTF-8 key.</summary>
    public RespValue? this[string key]
    {
        get
        {
            if (!Type.IsPairs() || Items is null)
            {
                return null;
            }

            for (int i = 0; i + 1 < Items.Length; i += 2)
            {
                if (Items[i].Text == key)
                {
                    return Items[i + 1];
                }
            }

            return null;
        }
    }

    public override string ToString() => Type switch
    {
        RespType.Integer => Integer.ToString(),
        RespType.Boolean => Boolean ? "true" : "false",
        RespType.Null => "(nil)",
        _ when Items is not null => $"{Type}[{Items.Length}]",
        _ => Text,
    };
}

/// <summary>
/// An <see cref="IRespVisitor"/> that materialises a reply into a <see cref="RespValue"/> tree.
/// </summary>
/// <remarks>
/// Intended for redirepl's own small internal replies. A cap guards against accidentally buffering a
/// huge user value: exceeding it throws rather than silently allocating hundreds of megabytes.
/// </remarks>
public sealed class RespValueBuilder : IRespVisitor
{
    public const long DefaultMaxBytes = 64L * 1024 * 1024;

    private readonly long _maxBytes;
    private readonly Stack<PendingAggregate> _pending = new();
    private long _bytesBuffered;
    private RespValue? _attributes;

    public RespValueBuilder(long maxBytes = DefaultMaxBytes) => _maxBytes = maxBytes;

    /// <summary>The reply built by the last completed <see cref="IRespVisitor"/> pass.</summary>
    public RespValue Result { get; private set; } = new() { Type = RespType.Null };

    public void OnReplyStart()
    {
        _pending.Clear();
        _bytesBuffered = 0;
        _attributes = null;
    }

    public void OnReplyEnd()
    {
    }

    public void OnScalar(in RespScalar value)
    {
        Track(value.Payload.Length);
        Add(new RespValue
        {
            Type = value.Type,
            Bytes = value.Payload.ToArray(),
            Integer = value.Integer,
            Boolean = value.Boolean,
            VerbatimEncoding = value.Type == RespType.VerbatimString
                ? Encoding.ASCII.GetString(value.VerbatimEncoding.ToArray())
                : null,
        });
    }

    public void OnAggregateStart(RespType type, long count)
    {
        long elements = type.IsPairs() ? count * 2 : count;
        if (elements > Array.MaxLength)
        {
            throw new RespProtocolException($"Aggregate reply declares {elements} elements.");
        }

        _pending.Push(new PendingAggregate(type, new RespValue[(int)elements]));
    }

    public void OnAggregateEnd(RespType type)
    {
        PendingAggregate finished = _pending.Pop();
        if (finished.Filled != finished.Items.Length)
        {
            throw new RespProtocolException(
                $"Aggregate reply declared {finished.Items.Length} elements but produced {finished.Filled}.");
        }

        Add(new RespValue { Type = finished.Type, Items = finished.Items });
    }

    public async ValueTask OnStreamedStringAsync(
        RespType type,
        long length,
        ReadOnlyMemory<byte> verbatimEncoding,
        System.IO.Pipelines.PipeReader body,
        CancellationToken cancellationToken)
    {
        Track(length);
        var buffer = new byte[length];
        int offset = 0;
        while (true)
        {
            System.IO.Pipelines.ReadResult result = await body.ReadAsync(cancellationToken).ConfigureAwait(false);
            foreach (ReadOnlyMemory<byte> segment in result.Buffer)
            {
                segment.CopyTo(buffer.AsMemory(offset));
                offset += segment.Length;
            }

            body.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
            {
                break;
            }
        }

        Add(new RespValue
        {
            Type = type,
            Bytes = buffer,
            VerbatimEncoding = type == RespType.VerbatimString
                ? Encoding.ASCII.GetString(verbatimEncoding.Span)
                : null,
        });
    }

    private void Track(long bytes)
    {
        _bytesBuffered += bytes;
        if (_bytesBuffered > _maxBytes)
        {
            throw new RespProtocolException(
                $"Reply exceeds the {_maxBytes} byte materialisation cap; use the streaming renderer instead.");
        }
    }

    private void Add(RespValue value)
    {
        if (value.Type == RespType.Attribute)
        {
            // Metadata for the value that follows, not a value itself — at any nesting level, so
            // it does not fill a slot in the aggregate containing it either.
            _attributes = value;
            return;
        }

        if (_attributes is not null)
        {
            value.Attributes = _attributes;
            _attributes = null;
        }

        if (_pending.Count > 0)
        {
            PendingAggregate current = _pending.Peek();
            current.Items[current.Filled] = value;
            current.Filled++;
            return;
        }

        Result = value;
    }

    private sealed class PendingAggregate(RespType type, RespValue[] items)
    {
        public RespType Type { get; } = type;

        public RespValue[] Items { get; } = items;

        public int Filled { get; set; }
    }
}
