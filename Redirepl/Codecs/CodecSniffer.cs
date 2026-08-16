namespace Redirepl.Codecs;

/// <summary>
/// Magic-byte detection for <c>auto</c> chains (DESIGN.md D4, §9.1).
/// </summary>
public static class CodecSniffer
{
    /// <summary>Bytes needed to identify any sniffable format.</summary>
    public const int PrefixLength = 4;

    /// <summary>Identifies a compression format from the start of a payload, or null.</summary>
    public static ICodec? Detect(ReadOnlySpan<byte> prefix)
    {
        foreach (ICodec codec in CodecRegistry.Sniffable)
        {
            if (prefix.StartsWith(codec.Magic))
            {
                return codec;
            }
        }

        return LooksLikeZlib(prefix) ? CodecRegistry.Find("zlib") : null;
    }

    /// <summary>
    /// zlib has no fixed signature: the first byte is a compression-method/window field and the
    /// two-byte header must be a multiple of 31. Deflate window sizes in practice give 0x78.
    /// </summary>
    private static bool LooksLikeZlib(ReadOnlySpan<byte> prefix) =>
        prefix.Length >= 2 &&
        prefix[0] == 0x78 &&
        ((prefix[0] << 8) | prefix[1]) % 31 == 0;

    /// <summary>
    /// Whether the payload plausibly starts a JSON document, used to pick <c>auto</c>'s formatter
    /// before committing to a full parse.
    /// </summary>
    public static bool LooksLikeJson(ReadOnlySpan<byte> payload)
    {
        foreach (byte b in payload)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            return b is (byte)'{' or (byte)'[' or (byte)'"' or (byte)'-'
                or (byte)'t' or (byte)'f' or (byte)'n'
                or >= (byte)'0' and <= (byte)'9';
        }

        return false;
    }

    /// <summary>Whether the bytes are valid UTF-8, which <c>auto</c> uses to choose text over hex.</summary>
    public static bool IsValidUtf8(ReadOnlySpan<byte> payload) =>
        System.Text.Unicode.Utf8.IsValid(payload);
}
