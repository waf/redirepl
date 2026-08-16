using System.Buffers;

namespace Redirepl.Codecs;

/// <summary>
/// The bytes to render after a decode chain ran, plus how they should be presented.
/// </summary>
/// <param name="Bytes">The decoded payload.</param>
/// <param name="Verbatim">
/// True when the result is formatter output and should be written raw and unquoted, the way
/// verbatim strings are. False means render it as an ordinary bulk string — quoted and escaped on
/// a terminal (DESIGN.md §9.1).
/// </param>
/// <param name="Diagnostic">
/// A message for stderr when a stage of an explicit chain failed. Null when everything succeeded,
/// and always null for <c>auto</c>, whose stages are guesses rather than assertions.
/// </param>
public readonly record struct DecodeResult(byte[] Bytes, bool Verbatim, string? Diagnostic);

/// <summary>Applies codec chains to reply payloads (DESIGN.md §9.1).</summary>
public static class CodecPipeline
{
    /// <summary>How many transforms <c>auto</c> will peel off before giving up.</summary>
    private const int MaxAutoStages = 4;

    /// <summary>
    /// True when the chain cannot be applied as a pure stream and needs the whole value in memory:
    /// <c>auto</c> has to sniff and re-sniff, JSON has to validate before emitting anything, and
    /// hex is an output-side encoder rather than a read-side one.
    /// </summary>
    public static bool RequiresBuffering(CodecChain chain) =>
        chain.IsAuto || chain.Formatter is CodecFormatter.Json or CodecFormatter.Hex;

    public static DecodeResult Decode(CodecChain chain, in ReadOnlySequence<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(chain);

        byte[] bytes = payload.ToArray();
        return chain.IsAuto ? DecodeAuto(bytes) : DecodeExplicit(chain, bytes);
    }

    private static DecodeResult DecodeExplicit(CodecChain chain, byte[] input)
    {
        byte[] current = input;

        foreach (ICodec codec in chain.Transforms)
        {
            try
            {
                current = ApplyTransform(codec, current);
            }
            catch (Exception ex) when (IsCodecFailure(ex))
            {
                // Fall back to the last stage that worked. An explicit chain is a user assertion,
                // so unlike `auto` this is surfaced loudly — but only on stderr, because a decode
                // failure is a display concern, not a command failure.
                return new DecodeResult(
                    current,
                    Verbatim: false,
                    $"decode error at stage '{codec.Name}': {Describe(ex)}; showing output of previous stage");
            }
        }

        return ApplyFormatter(chain.Formatter, current);
    }

    private static DecodeResult ApplyFormatter(CodecFormatter formatter, byte[] current)
    {
        switch (formatter)
        {
            case CodecFormatter.Utf8:
                return new DecodeResult(current, Verbatim: true, null);

            case CodecFormatter.Hex:
                return new DecodeResult(ToHex(current), Verbatim: true, null);

            case CodecFormatter.Json:
            {
                var output = new ArrayBufferWriter<byte>();
                if (JsonFormatter.TryFormat(new ReadOnlySequence<byte>(current), output, out string error))
                {
                    return new DecodeResult(output.WrittenSpan.ToArray(), Verbatim: true, null);
                }

                return new DecodeResult(
                    current,
                    Verbatim: false,
                    $"decode error at stage 'json': {error}; showing output of previous stage");
            }

            default:
                return new DecodeResult(current, Verbatim: false, null);
        }
    }

    /// <summary>
    /// Peels off recognised compression layers by magic bytes, then picks a presentation: JSON if
    /// it parses, else text if it is valid UTF-8, else a hex preview. Never reports an error,
    /// because every stage was a guess (DESIGN.md §9.1).
    /// </summary>
    private static DecodeResult DecodeAuto(byte[] input)
    {
        byte[] current = input;

        for (int stage = 0; stage < MaxAutoStages; stage++)
        {
            ICodec? codec = CodecSniffer.Detect(current.AsSpan(0, Math.Min(CodecSniffer.PrefixLength, current.Length)));
            if (codec is null)
            {
                break;
            }

            try
            {
                byte[] decoded = ApplyTransform(codec, current);
                current = decoded;
            }
            catch (Exception ex) when (IsCodecFailure(ex))
            {
                // The magic bytes lied, or the value is truncated. Show what we have.
                break;
            }
        }

        if (CodecSniffer.LooksLikeJson(current))
        {
            var output = new ArrayBufferWriter<byte>();
            if (JsonFormatter.TryFormat(new ReadOnlySequence<byte>(current), output, out _))
            {
                return new DecodeResult(output.WrittenSpan.ToArray(), Verbatim: true, null);
            }
        }

        return CodecSniffer.IsValidUtf8(current)
            ? new DecodeResult(current, Verbatim: false, null)
            : new DecodeResult(ToHex(current), Verbatim: true, null);
    }

    /// <summary>Runs one transform over a buffer.</summary>
    public static byte[] ApplyTransform(ICodec codec, byte[] input, CodecDirection direction = CodecDirection.Decode)
    {
        var output = new MemoryStream();

        if (direction == CodecDirection.Decode)
        {
            using var source = new MemoryStream(input, writable: false);
            using Stream decoded = codec.Wrap(source, CodecDirection.Decode);
            decoded.CopyTo(output);
        }
        else
        {
            // The wrapper must be disposed before reading the result: compression formats only
            // write their trailer on close.
            using (Stream encoder = codec.Wrap(output, CodecDirection.Encode))
            {
                encoder.Write(input, 0, input.Length);
            }
        }

        return output.ToArray();
    }

    /// <summary>
    /// Wraps a readable stream with a chain's transforms, so a huge value can be decoded as it
    /// streams rather than being buffered. The formatter is applied by the caller.
    /// </summary>
    public static Stream WrapForDecoding(CodecChain chain, Stream source)
    {
        Stream current = source;
        foreach (ICodec codec in chain.Transforms)
        {
            current = codec.Wrap(current, CodecDirection.Decode);
        }

        return current;
    }

    internal static byte[] ToHex(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> digits = "0123456789abcdef"u8;
        byte[] hex = new byte[bytes.Length * 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            hex[(i * 2) + 0] = digits[bytes[i] >> 4];
            hex[(i * 2) + 1] = digits[bytes[i] & 0x0f];
        }

        return hex;
    }

    /// <summary>
    /// Whether a stage's exception should degrade to "show the previous stage" rather than
    /// propagate.
    /// </summary>
    /// <remarks>
    /// Deliberately broad. A codec is handed bytes that may be anything at all, and each library
    /// signals bad input with its own type — <c>ZstdSharp.ZstdException</c>, K4os's own exceptions,
    /// <see cref="InvalidDataException"/>, <see cref="FormatException"/> — so enumerating them is a
    /// losing game and a missed one would crash the CLI over a mis-typed chain. Only genuinely
    /// fatal conditions and cancellation are allowed through.
    /// </remarks>
    private static bool IsCodecFailure(Exception ex) =>
        ex is not (OutOfMemoryException or StackOverflowException or OperationCanceledException);

    private static string Describe(Exception ex) =>
        ex.Message.TrimEnd('.', ' ');
}
