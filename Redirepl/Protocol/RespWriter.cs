using System.Buffers;
using System.Buffers.Text;

namespace Redirepl.Protocol;

/// <summary>
/// Frames outbound commands. Commands are always sent as arrays of bulk strings — never inline
/// mode — so any byte sequence the user typed reaches the server untouched (DESIGN.md §4.3).
/// </summary>
internal static class RespWriter
{
    private const int MaxHeaderLength = 24;

    public static void WriteArrayHeader(IBufferWriter<byte> writer, long count)
        => WriteHeader(writer, (byte)'*', count);

    public static void WriteBulkHeader(IBufferWriter<byte> writer, long length)
        => WriteHeader(writer, (byte)'$', length);

    public static void WriteBulkString(IBufferWriter<byte> writer, ReadOnlySpan<byte> payload)
    {
        WriteBulkHeader(writer, payload.Length);
        WriteRaw(writer, payload);
        WriteCrlf(writer);
    }

    public static void WriteRaw(IBufferWriter<byte> writer, ReadOnlySpan<byte> payload)
    {
        while (!payload.IsEmpty)
        {
            Span<byte> span = writer.GetSpan(1);
            int take = Math.Min(span.Length, payload.Length);
            payload[..take].CopyTo(span);
            writer.Advance(take);
            payload = payload[take..];
        }
    }

    public static void WriteCrlf(IBufferWriter<byte> writer)
    {
        Span<byte> span = writer.GetSpan(2);
        span[0] = (byte)'\r';
        span[1] = (byte)'\n';
        writer.Advance(2);
    }

    private static void WriteHeader(IBufferWriter<byte> writer, byte prefix, long value)
    {
        Span<byte> span = writer.GetSpan(MaxHeaderLength);
        span[0] = prefix;
        if (!Utf8Formatter.TryFormat(value, span[1..], out int written))
        {
            throw new InvalidOperationException("Failed to format a RESP header.");
        }

        span[written + 1] = (byte)'\r';
        span[written + 2] = (byte)'\n';
        writer.Advance(written + 3);
    }
}
