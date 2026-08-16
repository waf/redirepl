using System.Buffers;
using System.Buffers.Text;
using System.IO.Pipelines;
using System.Text;

namespace Redirepl.Rendering;

/// <summary>
/// UTF-8 output buffer over stdout or a file. Renderers write bytes straight through it, so no
/// reply ever round-trips through a <see cref="string"/> (DESIGN.md §7, §10).
/// </summary>
public sealed class OutputSink : IBufferWriter<byte>, IDisposable
{
    private const int DefaultCapacity = 64 * 1024;

    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private byte[] _buffer;
    private int _written;
    private bool _disposed;

    public OutputSink(Stream stream, bool ownsStream = false, int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _ownsStream = ownsStream;
        _buffer = ArrayPool<byte>.Shared.Rent(capacity);
    }

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _buffer.Length - _written);
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.Length > _buffer.Length)
        {
            Flush();
            _stream.Write(data);
            return;
        }

        EnsureCapacity(data.Length);
        data.CopyTo(_buffer.AsSpan(_written));
        _written += data.Length;
    }

    public void Write(in ReadOnlySequence<byte> data)
    {
        if (data.IsSingleSegment)
        {
            Write(data.FirstSpan);
            return;
        }

        foreach (ReadOnlyMemory<byte> segment in data)
        {
            Write(segment.Span);
        }
    }

    public void WriteByte(byte value)
    {
        EnsureCapacity(1);
        _buffer[_written++] = value;
    }

    /// <summary>Writes text as UTF-8. Used for redirepl's own messages, never for reply payloads.</summary>
    public void WriteText(string text)
    {
        int max = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (max > _buffer.Length)
        {
            Flush();
            _stream.Write(Encoding.UTF8.GetBytes(text));
            return;
        }

        EnsureCapacity(max);
        _written += Encoding.UTF8.GetBytes(text, _buffer.AsSpan(_written));
    }

    public void WriteInt64(long value)
    {
        EnsureCapacity(24);
        if (!Utf8Formatter.TryFormat(value, _buffer.AsSpan(_written), out int bytes))
        {
            throw new InvalidOperationException("Failed to format an integer.");
        }

        _written += bytes;
    }

    public void WriteSpaces(int count)
    {
        while (count > 0)
        {
            EnsureCapacity(1);
            int take = Math.Min(count, _buffer.Length - _written);
            _buffer.AsSpan(_written, take).Fill((byte)' ');
            _written += take;
            count -= take;
        }
    }

    /// <summary>
    /// Streams a reply body straight to the destination. The sink's own buffer is flushed first so
    /// ordering is preserved, then bytes go to the stream without a further copy through this class.
    /// </summary>
    public async ValueTask CopyFromAsync(PipeReader reader, CancellationToken cancellationToken)
    {
        Flush();
        await reader.CopyToAsync(_stream, cancellationToken).ConfigureAwait(false);
    }

    public void Flush()
    {
        if (_written == 0)
        {
            return;
        }

        _stream.Write(_buffer.AsSpan(0, _written));
        _written = 0;
        _stream.Flush();
    }

    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint <= 0)
        {
            sizeHint = 1;
        }

        if (_buffer.Length - _written >= sizeHint)
        {
            return;
        }

        Flush();
        if (_buffer.Length < sizeHint)
        {
            byte[] old = _buffer;
            _buffer = ArrayPool<byte>.Shared.Rent(sizeHint);
            ArrayPool<byte>.Shared.Return(old);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            Flush();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
            if (_ownsStream)
            {
                _stream.Dispose();
            }
        }
    }
}
