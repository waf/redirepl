using System.Buffers;
using System.IO.Pipelines;
using Redirepl.Codecs;
using Redirepl.Protocol;

namespace Redirepl.Rendering;

/// <summary>
/// Applies a decode chain to the bulk-string payloads of a reply before it reaches the renderer
/// (DESIGN.md §9.1).
/// </summary>
/// <remarks>
/// <para>
/// Decoding applies to bulk strings anywhere in a reply — scalars and aggregate elements alike, so
/// <c>HGETALL | zstd,json</c> decodes each field value — but never to map keys, and never to the
/// other RESP types, whose meaning does not depend on an encoding.
/// </para>
/// <para>
/// Formatter output is handed to the renderer as a <see cref="RespType.VerbatimString"/>, which is
/// exactly the "written verbatim, unquoted, multi-line" treatment §9.1 asks for; results that are
/// still opaque bytes stay a <see cref="RespType.BulkString"/> so a terminal quotes and escapes
/// them as usual.
/// </para>
/// </remarks>
public sealed class DecodingVisitor : IRespVisitor
{
    /// <summary>Largest streamed value that will be buffered so a buffering chain can be applied.</summary>
    public const long MaxBufferedBytes = JsonFormatter.MaxInputBytes;

    private readonly IRespVisitor _inner;
    private readonly CodecChain _chain;
    private readonly TextWriter _diagnostics;

    private RespType[] _types = new RespType[16];
    private long[] _indexes = new long[16];
    private int _depth;

    public DecodingVisitor(IRespVisitor inner, CodecChain chain, TextWriter diagnostics)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(diagnostics);

        _inner = inner;
        _chain = chain;
        _diagnostics = diagnostics;
    }

    public void OnReplyStart()
    {
        _depth = 0;
        _inner.OnReplyStart();
    }

    public void OnReplyEnd() => _inner.OnReplyEnd();

    public void OnScalar(in RespScalar value)
    {
        if (value.Type != RespType.BulkString || IsMapKey())
        {
            _inner.OnScalar(value);
            AfterValue();
            return;
        }

        DecodeResult result = CodecPipeline.Decode(_chain, value.Payload);
        Report(result.Diagnostic);

        _inner.OnScalar(new RespScalar(
            result.Verbatim ? RespType.VerbatimString : RespType.BulkString,
            new ReadOnlySequence<byte>(result.Bytes)));

        AfterValue();
    }

    public void OnAggregateStart(RespType type, long count)
    {
        _inner.OnAggregateStart(type, count);
        Push(type);
    }

    public void OnAggregateEnd(RespType type)
    {
        _depth--;
        _inner.OnAggregateEnd(type);

        // An attribute does not occupy an element slot, so counting it would flip the key/value
        // parity of a surrounding map and start decoding keys instead of values.
        if (type != RespType.Attribute)
        {
            AfterValue();
        }
    }

    public async ValueTask OnStreamedStringAsync(
        RespType type,
        long length,
        ReadOnlyMemory<byte> verbatimEncoding,
        PipeReader body,
        CancellationToken cancellationToken)
    {
        if (type != RespType.BulkString || IsMapKey())
        {
            await _inner
                .OnStreamedStringAsync(type, length, verbatimEncoding, body, cancellationToken)
                .ConfigureAwait(false);
            AfterValue();
            return;
        }

        if (CodecPipeline.RequiresBuffering(_chain))
        {
            await DecodeBufferedAsync(length, body, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await DecodeStreamedAsync(body, cancellationToken).ConfigureAwait(false);
        }

        AfterValue();
    }

    /// <summary>
    /// Chains that must see the whole value — <c>auto</c> and the JSON/hex formatters — buffer it,
    /// up to a limit past which decoding is skipped rather than risking the process.
    /// </summary>
    private async ValueTask DecodeBufferedAsync(long length, PipeReader body, CancellationToken cancellationToken)
    {
        if (length > MaxBufferedBytes)
        {
            Report($"value is {length:N0} bytes, above the {MaxBufferedBytes:N0} byte limit for " +
                   $"'{_chain.Spec}'; showing it undecoded");

            await _inner
                .OnStreamedStringAsync(RespType.BulkString, length, default, body, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var buffer = new ArrayBufferWriter<byte>((int)Math.Max(1024, length));
        while (true)
        {
            ReadResult read = await body.ReadAsync(cancellationToken).ConfigureAwait(false);
            foreach (ReadOnlyMemory<byte> segment in read.Buffer)
            {
                buffer.Write(segment.Span);
            }

            body.AdvanceTo(read.Buffer.End);
            if (read.IsCompleted)
            {
                break;
            }
        }

        DecodeResult result = CodecPipeline.Decode(_chain, new ReadOnlySequence<byte>(buffer.WrittenMemory));
        Report(result.Diagnostic);

        _inner.OnScalar(new RespScalar(
            result.Verbatim ? RespType.VerbatimString : RespType.BulkString,
            new ReadOnlySequence<byte>(result.Bytes)));
    }

    /// <summary>
    /// Transform-only chains compose as pure streams, so a huge value is decoded on the way to the
    /// renderer and never materialised.
    /// </summary>
    private async ValueTask DecodeStreamedAsync(PipeReader body, CancellationToken cancellationToken)
    {
        RespType rendered = _chain.Formatter == CodecFormatter.Utf8
            ? RespType.VerbatimString
            : RespType.BulkString;

        Stream source = body.AsStream(leaveOpen: true);
        Stream decoded = CodecPipeline.WrapForDecoding(_chain, source);
        try
        {
            // Length is unknown until the chain has run, which the renderers do not need.
            await _inner
                .OnStreamedStringAsync(rendered, -1, default, PipeReader.Create(decoded), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report($"decode error for '{_chain.Spec}': {ex.Message.TrimEnd('.', ' ')}");
        }
        finally
        {
            if (!ReferenceEquals(decoded, source))
            {
                await decoded.DisposeAsync().ConfigureAwait(false);
            }

            await source.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Report(string? diagnostic)
    {
        if (diagnostic is not null)
        {
            // stderr, so stdout stays payload-only and the exit code is unaffected: a decode
            // failure is a display concern, not a command failure.
            _diagnostics.WriteLine($"({diagnostic})");
        }
    }

    /// <summary>True when the next value is a map or attribute key, which is never decoded.</summary>
    private bool IsMapKey() =>
        _depth > 0 && _types[_depth - 1].IsPairs() && (_indexes[_depth - 1] & 1) == 0;

    private void Push(RespType type)
    {
        if (_depth == _types.Length)
        {
            Array.Resize(ref _types, _types.Length * 2);
            Array.Resize(ref _indexes, _indexes.Length * 2);
        }

        _types[_depth] = type;
        _indexes[_depth] = 0;
        _depth++;
    }

    private void AfterValue()
    {
        if (_depth > 0)
        {
            _indexes[_depth - 1]++;
        }
    }
}
