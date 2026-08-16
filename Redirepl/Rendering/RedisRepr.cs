using System.Buffers;

namespace Redirepl.Rendering;

/// <summary>
/// Reimplementation of redis' <c>sdscatrepr</c> — the quoting used for bulk strings in the human
/// output format (DESIGN.md §7.1).
/// </summary>
/// <remarks>
/// The escape is byte-wise and stateless, which is what makes it safe to apply to a huge value one
/// pipe segment at a time: no escape sequence can straddle a chunk boundary. <see cref="Escaper"/>
/// owns the loop; this file owns the table.
/// </remarks>
internal static class RedisRepr
{
    private static ReadOnlySpan<byte> HexDigits => "0123456789abcdef"u8;

    public static void WriteQuoted(OutputSink sink, in ReadOnlySequence<byte> payload)
    {
        sink.WriteByte((byte)'"');
        foreach (ReadOnlyMemory<byte> segment in payload)
        {
            WriteEscaped(sink, segment.Span);
        }

        sink.WriteByte((byte)'"');
    }

    /// <summary>Escapes one chunk. Safe to call repeatedly across a streamed payload.</summary>
    public static void WriteEscaped(OutputSink sink, ReadOnlySpan<byte> payload) =>
        Escaper.Write<RedisEscaper>(sink, payload);

    private readonly struct RedisEscaper : IByteEscaper
    {
        // The short escapes below are all C0 bytes, so non-printable already covers them; only the
        // quote and the backslash are printable characters that still have to be escaped.
        public static bool NeedsEscape(byte value) =>
            value is < 0x20 or > 0x7e or (byte)'"' or (byte)'\\';

        public static void WriteEscape(OutputSink sink, byte value)
        {
            ReadOnlySpan<byte> escape = value switch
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

            if (!escape.IsEmpty)
            {
                sink.Write(escape);
                return;
            }

            Span<byte> hex = sink.GetSpan(4);
            hex[0] = (byte)'\\';
            hex[1] = (byte)'x';
            hex[2] = HexDigits[value >> 4];
            hex[3] = HexDigits[value & 0x0f];
            sink.Advance(4);
        }
    }
}
