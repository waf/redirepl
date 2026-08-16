using System.Buffers;

namespace Redirepl.Codecs;

/// <summary>Reads hexadecimal text from an inner stream and yields the bytes it encodes.</summary>
internal sealed class HexDecodeStream(Stream inner) : Stream
{
    private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(8 * 1024);
    private int _bufferLength;
    private int _bufferPosition;
    private int _pending = -1;
    private bool _disposed;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int written = 0;
        while (written < buffer.Length)
        {
            // Carry unconsumed input across calls; a single Read of the caller's buffer may not
            // consume everything the inner stream handed over.
            if (_bufferPosition == _bufferLength)
            {
                _bufferLength = inner.Read(_buffer, 0, _buffer.Length);
                _bufferPosition = 0;

                if (_bufferLength == 0)
                {
                    if (_pending >= 0)
                    {
                        throw new FormatException("Hexadecimal input ended with an odd number of digits.");
                    }

                    break;
                }
            }

            byte c = _buffer[_bufferPosition++];
            if (c is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')
            {
                continue;
            }

            int value = FromHexDigit(c);
            if (_pending < 0)
            {
                _pending = value;
                continue;
            }

            buffer[written++] = (byte)((_pending << 4) | value);
            _pending = -1;
        }

        return written;
    }

    private static int FromHexDigit(byte c) => c switch
    {
        >= (byte)'0' and <= (byte)'9' => c - '0',
        >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
        _ => throw new FormatException($"'{(char)c}' is not a hexadecimal digit."),
    };

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            ArrayPool<byte>.Shared.Return(_buffer);
        }

        base.Dispose(disposing);
    }
}

/// <summary>Writes bytes to an inner stream as lowercase hexadecimal text.</summary>
internal sealed class HexEncodeStream(Stream inner) : Stream
{
    private static ReadOnlySpan<byte> Digits => "0123456789abcdef"u8;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Span<byte> encoded = stackalloc byte[512];
        int written = 0;

        foreach (byte b in buffer)
        {
            encoded[written++] = Digits[b >> 4];
            encoded[written++] = Digits[b & 0x0f];

            if (written == encoded.Length)
            {
                inner.Write(encoded);
                written = 0;
            }
        }

        if (written > 0)
        {
            inner.Write(encoded[..written]);
        }
    }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
