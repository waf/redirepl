using System.IO.Pipelines;
using Redic.Protocol;

namespace Redic.Rendering;

/// <summary>
/// The <c>--raw</c> format: bare payload bytes, aggregates joined by <c>-d</c> and whole replies
/// terminated by <c>-D</c> (DESIGN.md §7.2). This is the binary-safe path — <c>redic GET k &gt; f</c>
/// and <c>redic -o f GET k</c> both produce the exact value bytes.
/// </summary>
public sealed class RawRenderer : IRespVisitor
{
    private readonly OutputSink _sink;
    private readonly byte[] _multiBulkDelimiter;
    private readonly byte[] _commandDelimiter;

    private Frame[] _stack = new Frame[16];
    private int _depth;

    public RawRenderer(OutputSink sink, byte[] multiBulkDelimiter, byte[] commandDelimiter)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _multiBulkDelimiter = multiBulkDelimiter;
        _commandDelimiter = commandDelimiter;
    }

    public void OnReplyStart() => _depth = 0;

    public void OnReplyEnd() => _sink.Write(_commandDelimiter);

    public void OnScalar(in RespScalar value)
    {
        BeginElement();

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

        AdvanceIndex();
    }

    public void OnAggregateStart(RespType type, long count)
    {
        BeginElement();
        PushFrame(type);
    }

    public void OnAggregateEnd(RespType type)
    {
        _depth--;
        AdvanceIndex();
    }

    public async ValueTask OnStreamedStringAsync(
        RespType type,
        long length,
        ReadOnlyMemory<byte> verbatimEncoding,
        PipeReader body,
        CancellationToken cancellationToken)
    {
        BeginElement();
        await _sink.CopyFromAsync(body, cancellationToken).ConfigureAwait(false);

        if (type == RespType.BulkError)
        {
            _sink.WriteByte((byte)'\n');
        }

        AdvanceIndex();
    }

    private void BeginElement()
    {
        if (_depth == 0)
        {
            return;
        }

        ref Frame frame = ref _stack[_depth - 1];
        if (frame.Index == 0)
        {
            return;
        }

        // Within a map, a key and its value are separated by a space; everything else by -d.
        bool insideMapPair = frame.Type.IsPairs() && (frame.Index & 1) == 1;
        _sink.Write(insideMapPair ? " "u8 : _multiBulkDelimiter);
    }

    private void AdvanceIndex()
    {
        if (_depth > 0)
        {
            _stack[_depth - 1].Index++;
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
