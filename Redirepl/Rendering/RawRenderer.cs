using System.IO.Pipelines;
using Redirepl.Protocol;

namespace Redirepl.Rendering;

/// <summary>
/// The <c>--raw</c> format: bare payload bytes, aggregates joined by <c>-d</c> and whole replies
/// terminated by <c>-D</c> (DESIGN.md §7.2). This is the binary-safe path — <c>redirepl GET k &gt; f</c>
/// and <c>redirepl -o f GET k</c> both produce the exact value bytes.
/// </summary>
/// <remarks>
/// Attributes are dropped, as they are for every machine-readable format — see
/// <see cref="AttributeSkippingRenderer"/>. Here the reason is the sharpest of the three:
/// <c>redirepl -o file GET k</c> must produce exactly the value's bytes.
/// </remarks>
public sealed class RawRenderer : AttributeSkippingRenderer
{
    private readonly OutputSink _sink;
    private readonly byte[] _multiBulkDelimiter;
    private readonly byte[] _commandDelimiter;

    public RawRenderer(OutputSink sink, byte[] multiBulkDelimiter, byte[] commandDelimiter)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _multiBulkDelimiter = multiBulkDelimiter;
        _commandDelimiter = commandDelimiter;
    }

    public override void OnReplyEnd() => _sink.Write(_commandDelimiter);

    private protected override void BeginElement()
    {
        if (Depth == 0 || Top.Index == 0)
        {
            return;
        }

        // Within a map, a key and its value are separated by a space; everything else by -d.
        bool insideMapPair = Top.Type.IsPairs() && (Top.Index & 1) == 1;
        _sink.Write(insideMapPair ? " "u8 : _multiBulkDelimiter);
    }

    private protected override void WriteScalar(in RespScalar value)
    {
        switch (value.Type)
        {
            case RespType.Null:
                // Nothing at all, not even a placeholder.
                break;

            case RespType.SimpleError:
            case RespType.BulkError:
                _sink.Write(value.Payload);
                _sink.WriteByte((byte)'\n');
                break;

            case RespType.Boolean:
                // Matches redis-cli, which prints the human form even in raw mode.
                _sink.Write(value.Boolean ? "(true)"u8 : "(false)"u8);
                break;

            default:
                _sink.Write(value.Payload);
                break;
        }
    }

    private protected override async ValueTask WriteStreamedAsync(
        RespType type,
        PipeReader body,
        CancellationToken cancellationToken)
    {
        await _sink.CopyFromAsync(body, cancellationToken).ConfigureAwait(false);

        if (type == RespType.BulkError)
        {
            _sink.WriteByte((byte)'\n');
        }
    }
}
