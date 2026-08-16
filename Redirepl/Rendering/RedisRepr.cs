using System.Buffers;

namespace Redirepl.Rendering;

/// <summary>
/// Reimplementation of redis' <c>sdscatrepr</c> — the quoting used for bulk strings in the human
/// output format (DESIGN.md §7.1).
/// </summary>
/// <remarks>
/// The escape is byte-wise and stateless, which is what makes it safe to apply to a huge value one
/// pipe segment at a time: no escape sequence can straddle a chunk boundary.
/// </remarks>
internal static class RedisRepr
{
    private static ReadOnlySpan<byte> HexDigits => "0123456789abcdef"u8;

    public static void WriteQuoted(OutputSink sink, in ReadOnlySequence<byte> payload)
    {
        sink.WriteByte((byte)'"');
        if (payload.IsSingleSegment)
        {
            WriteEscaped(sink, payload.FirstSpan);
        }
        else
        {
            foreach (ReadOnlyMemory<byte> segment in payload)
            {
                WriteEscaped(sink, segment.Span);
            }
        }

        sink.WriteByte((byte)'"');
    }

    /// <summary>Escapes one chunk. Safe to call repeatedly across a streamed payload.</summary>
    public static void WriteEscaped(OutputSink sink, ReadOnlySpan<byte> payload)
    {
        int literalStart = 0;
        for (int i = 0; i < payload.Length; i++)
        {
            byte b = payload[i];
            ReadOnlySpan<byte> escape = b switch
            {
                (byte)'\\' => "\\\\"u8,
                (byte)'"' => "\\\""u8,
                (byte)'\n' => "\\n"u8,
                (byte)'\r' => "\\r"u8,
                (byte)'\t' => "\\t"u8,
                0x07 => "\\a"u8,
                0x08 => "\\b"u8,
                _ => default,
            };

            bool printable = b is >= 0x20 and < 0x7f;
            if (escape.IsEmpty && printable)
            {
                continue;
            }

            if (i > literalStart)
            {
                sink.Write(payload[literalStart..i]);
            }

            literalStart = i + 1;

            if (!escape.IsEmpty)
            {
                sink.Write(escape);
                continue;
            }

            Span<byte> hex = sink.GetSpan(4);
            hex[0] = (byte)'\\';
            hex[1] = (byte)'x';
            hex[2] = HexDigits[b >> 4];
            hex[3] = HexDigits[b & 0x0f];
            sink.Advance(4);
        }

        if (literalStart < payload.Length)
        {
            sink.Write(payload[literalStart..]);
        }
    }
}
