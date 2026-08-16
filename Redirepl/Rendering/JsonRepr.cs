using System.Buffers;

namespace Redirepl.Rendering;

/// <summary>
/// JSON string escaping for the <c>--json</c> and <c>--quoted-json</c> formats (DESIGN.md §7.3).
/// </summary>
/// <remarks>
/// <para>
/// Both escapes are byte-wise and stateless, which is what lets a streamed multi-megabyte value be
/// escaped one pipe segment at a time — no escape sequence can straddle a chunk boundary.
/// </para>
/// <para>
/// <see cref="WriteEscaped"/> matches redis-cli byte for byte: <c>"</c>, <c>\</c> and the five
/// short control escapes, <c>\u00XX</c> for the remaining C0 bytes, and everything from
/// <c>0x20</c> up copied through unchanged. Bytes above <c>0x7f</c> therefore pass through raw, so
/// a value that is not valid UTF-8 produces a JSON document no stricter parser will accept — which
/// is exactly why <c>--quoted-json</c> exists.
/// </para>
/// </remarks>
internal static class JsonRepr
{
    private static ReadOnlySpan<byte> HexDigits => "0123456789abcdef"u8;

    public static void WriteQuoted(OutputSink sink, in ReadOnlySequence<byte> payload, bool quotedAscii)
    {
        sink.WriteByte((byte)'"');
        foreach (ReadOnlyMemory<byte> segment in payload)
        {
            Write(sink, segment.Span, quotedAscii);
        }

        sink.WriteByte((byte)'"');
    }

    /// <summary>Escapes one chunk. Safe to call repeatedly across a streamed payload.</summary>
    public static void Write(OutputSink sink, ReadOnlySpan<byte> payload, bool quotedAscii)
    {
        if (quotedAscii)
        {
            WriteReprEscaped(sink, payload);
        }
        else
        {
            WriteEscaped(sink, payload);
        }
    }

    /// <summary>Plain JSON string escaping, over raw payload bytes.</summary>
    private static void WriteEscaped(OutputSink sink, ReadOnlySpan<byte> payload)
    {
        int literalStart = 0;
        for (int i = 0; i < payload.Length; i++)
        {
            byte b = payload[i];
            ReadOnlySpan<byte> escape = b switch
            {
                (byte)'"' => "\\\""u8,
                (byte)'\\' => "\\\\"u8,
                (byte)'\b' => "\\b"u8,
                (byte)'\f' => "\\f"u8,
                (byte)'\n' => "\\n"u8,
                (byte)'\r' => "\\r"u8,
                (byte)'\t' => "\\t"u8,
                _ => default,
            };

            if (escape.IsEmpty && b >= 0x20)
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

            WriteUnicodeEscape(sink, b);
        }

        if (literalStart < payload.Length)
        {
            sink.Write(payload[literalStart..]);
        }
    }

    /// <summary>
    /// <c>--quoted-json</c>: the <c>sdscatrepr</c> escape of <see cref="RedisRepr"/>, then JSON
    /// escaping of that text, fused into one pass.
    /// </summary>
    /// <remarks>
    /// The result is pure printable ASCII, so it survives any transport and any parser, which is
    /// the entire point of the format. redirepl differs from redis-cli here: redis-cli escapes the
    /// backslash that <c>sdscatrepr</c> emits in front of a quote but not the quote itself, so a
    /// value containing <c>"</c> ends its JSON string early and the document does not parse.
    /// </remarks>
    private static void WriteReprEscaped(OutputSink sink, ReadOnlySpan<byte> payload)
    {
        int literalStart = 0;
        for (int i = 0; i < payload.Length; i++)
        {
            byte b = payload[i];

            // Left column: what sdscatrepr produces. Right column: that text, JSON-escaped.
            ReadOnlySpan<byte> escape = b switch
            {
                (byte)'\\' => "\\\\\\\\"u8,  // \\   -> \\\\
                (byte)'"' => "\\\\\\\""u8,   // \"   -> \\\"
                (byte)'\n' => "\\\\n"u8,     // \n   -> \\n
                (byte)'\r' => "\\\\r"u8,
                (byte)'\t' => "\\\\t"u8,
                0x07 => "\\\\a"u8,
                0x08 => "\\\\b"u8,
                _ => default,
            };

            if (escape.IsEmpty && b is >= 0x20 and < 0x7f)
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

            // \xhh -> \\xhh
            Span<byte> hex = sink.GetSpan(5);
            hex[0] = (byte)'\\';
            hex[1] = (byte)'\\';
            hex[2] = (byte)'x';
            hex[3] = HexDigits[b >> 4];
            hex[4] = HexDigits[b & 0x0f];
            sink.Advance(5);
        }

        if (literalStart < payload.Length)
        {
            sink.Write(payload[literalStart..]);
        }
    }

    private static void WriteUnicodeEscape(OutputSink sink, byte value)
    {
        Span<byte> escape = sink.GetSpan(6);
        escape[0] = (byte)'\\';
        escape[1] = (byte)'u';
        escape[2] = (byte)'0';
        escape[3] = (byte)'0';
        escape[4] = HexDigits[value >> 4];
        escape[5] = HexDigits[value & 0x0f];
        sink.Advance(6);
    }

    /// <summary>
    /// Whether a numeric payload can be emitted as a bare JSON number.
    /// </summary>
    /// <remarks>
    /// RESP doubles are text on the wire, so they are copied through verbatim rather than
    /// round-tripped through <see cref="double"/>. The exceptions are <c>inf</c>, <c>-inf</c> and
    /// <c>nan</c>, which JSON cannot express as numbers; those become strings so the document still
    /// parses. redis-cli writes them bare, producing output no JSON parser accepts.
    /// </remarks>
    public static bool IsJsonNumber(in ReadOnlySequence<byte> payload)
    {
        if (payload.Length is 0 or > 64)
        {
            return false;
        }

        Span<byte> buffer = stackalloc byte[64];
        payload.CopyTo(buffer);
        ReadOnlySpan<byte> text = buffer[..(int)payload.Length];

        int i = text[0] == (byte)'-' ? 1 : 0;
        int digits = 0;
        bool seenDot = false;
        bool seenExponent = false;

        for (; i < text.Length; i++)
        {
            byte b = text[i];
            if (b is >= (byte)'0' and <= (byte)'9')
            {
                digits++;
                continue;
            }

            if (b is (byte)'.' && !seenDot && !seenExponent && digits > 0)
            {
                seenDot = true;
                continue;
            }

            if (b is (byte)'e' or (byte)'E' && !seenExponent && digits > 0)
            {
                seenExponent = true;
                if (i + 1 < text.Length && text[i + 1] is (byte)'+' or (byte)'-')
                {
                    i++;
                }

                digits = 0;
                continue;
            }

            return false;
        }

        return digits > 0;
    }
}
