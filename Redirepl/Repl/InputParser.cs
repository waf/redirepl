using Redirepl.Codecs;
using System.Text;

namespace Redirepl.Repl;

/// <summary>
/// Splits a line of REPL input into command arguments using redis-cli's quoting rules
/// (DESIGN.md §8.3), and strips the leading repeat count of <c>5 INCR x</c>.
/// </summary>
/// <remarks>
/// <para>
/// This is a reimplementation of redis' <c>sdssplitargs</c>, verified against redis-cli 8.10.0.
/// The rules that are easy to get wrong:
/// </para>
/// <list type="bullet">
/// <item><c>\xHH</c> is an escape only inside double quotes;</item>
/// <item>inside single quotes the only escape is <c>\'</c>;</item>
/// <item>a closing quote must be followed by whitespace or end of line, so <c>"ab"c</c> is an
/// error rather than the token <c>abc</c>;</item>
/// <item>an unknown escape such as <c>\z</c> yields the literal character.</item>
/// </list>
/// <para>
/// Tokens are <see cref="byte"/> arrays, not strings, because <c>\xHH</c> can produce any byte and
/// arguments must stay binary-safe all the way to the socket.
/// </para>
/// </remarks>
public static class InputParser
{
    /// <summary>The message redis-cli prints for a malformed line; matched for parity.</summary>
    public const string InvalidArgumentsMessage = "Invalid argument(s)";

    public const string InvalidRepeatMessage = "Invalid redirepl repeat command option value.";

    public static ParsedCommand Parse(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        if (!TryTokenize(line, out List<InputToken> tokens, out int errorPosition))
        {
            return ParsedCommand.Failed(InvalidArgumentsMessage, errorPosition);
        }

        if (tokens.Count == 0)
        {
            return ParsedCommand.Empty;
        }

        ExtractSuffixes(tokens, out CodecChain? decode, out string? outputFile);
        if (tokens.Count == 0)
        {
            return ParsedCommand.Empty;
        }

        long repeat = 1;
        int firstArgument = 0;

        // A leading integer is a repeat count, but only when something follows it; a lone "5" is
        // just a (bogus) command name. Matches redis-cli, including rejecting counts below 1.
        if (tokens.Count > 1 && TryReadRepeatCount(tokens[0], out long parsed))
        {
            if (parsed < 1)
            {
                return ParsedCommand.Failed(InvalidRepeatMessage, tokens[0].Start);
            }

            repeat = parsed;
            firstArgument = 1;
        }

        return new ParsedCommand
        {
            Repeat = repeat,
            Tokens = tokens,
            FirstArgumentIndex = firstArgument,
            Decode = decode,
            OutputFile = outputFile,
        };
    }

    /// <summary>
    /// Strips the trailing <c>| chain</c> and <c>&gt; file</c> suffixes (DESIGN.md §9.3).
    /// </summary>
    /// <remarks>
    /// They are only recognised when <c>|</c> or <c>&gt;</c> is an unquoted standalone token, and
    /// for <c>|</c> only when every segment of what follows names a codec. That is what keeps
    /// <c>SET k "|"</c> and <c>LPUSH l &gt;</c> working as ordinary arguments — a Redis client must
    /// not swallow values that happen to look like shell syntax.
    /// </remarks>
    private static void ExtractSuffixes(List<InputToken> tokens, out CodecChain? decode, out string? outputFile)
    {
        decode = null;
        outputFile = null;

        // Rightmost first: `GET k | zstd > out.bin` writes the decoded value.
        if (tokens.Count >= 2 && IsStandalone(tokens[^2], (byte)'>'))
        {
            outputFile = tokens[^1].Text;
            tokens.RemoveRange(tokens.Count - 2, 2);
        }

        // TryParse already fails unless every segment names a codec, which is exactly the rule
        // that separates a chain from an ordinary argument.
        if (tokens.Count >= 2 &&
            IsStandalone(tokens[^2], (byte)'|') &&
            CodecChain.TryParse(tokens[^1].Text, out CodecChain chain, out _))
        {
            decode = chain;
            tokens.RemoveRange(tokens.Count - 2, 2);
        }
    }

    private static bool IsStandalone(InputToken token, byte symbol) =>
        token.Kind == InputTokenKind.Unquoted && token.Value is [var only] && only == symbol;

    /// <summary>
    /// Splits <paramref name="line"/> into tokens, recording each token's span in the original text
    /// so the highlighter can colour it.
    /// </summary>
    /// <param name="errorPosition">Index at which parsing failed, or -1.</param>
    public static bool TryTokenize(string line, out List<InputToken> tokens, out int errorPosition)
        => Tokenize(line, tolerant: false, out tokens, out errorPosition);

    /// <summary>
    /// Tokenizes a line that is still being typed, so <c>GET "my ke</c> yields a partial token
    /// instead of failing. Used for completion and highlighting, never for execution.
    /// </summary>
    public static IReadOnlyList<InputToken> TokenizeForEditing(string line)
    {
        Tokenize(line, tolerant: true, out List<InputToken> tokens, out _);
        return tokens;
    }

    private static bool Tokenize(string line, bool tolerant, out List<InputToken> tokens, out int errorPosition)
    {
        tokens = [];
        errorPosition = -1;

        int i = 0;
        while (true)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i]))
            {
                i++;
            }

            if (i >= line.Length)
            {
                return true;
            }

            int start = i;
            var value = new List<byte>();
            InputTokenKind kind = line[i] switch
            {
                '"' => InputTokenKind.DoubleQuoted,
                '\'' => InputTokenKind.SingleQuoted,
                _ => InputTokenKind.Unquoted,
            };

            if (!TryReadToken(line, ref i, value, out errorPosition))
            {
                if (!tolerant)
                {
                    return false;
                }

                // Keep whatever was decoded before the line ran out, spanning to end of input.
                tokens.Add(new InputToken(value.ToArray(), start, line.Length - start, kind));
                return true;
            }

            tokens.Add(new InputToken(value.ToArray(), start, i - start, kind));
        }
    }

    private static bool TryReadToken(string line, ref int i, List<byte> value, out int errorPosition)
    {
        bool inDoubleQuotes = false;
        bool inSingleQuotes = false;
        errorPosition = -1;

        while (true)
        {
            if (i >= line.Length)
            {
                if (inDoubleQuotes || inSingleQuotes)
                {
                    errorPosition = line.Length;
                    return false;
                }

                return true;
            }

            char c = line[i];

            if (inDoubleQuotes)
            {
                if (c == '\\' && i + 3 < line.Length && line[i + 1] == 'x' &&
                    IsHexDigit(line[i + 2]) && IsHexDigit(line[i + 3]))
                {
                    value.Add((byte)((HexValue(line[i + 2]) << 4) | HexValue(line[i + 3])));
                    i += 4;
                    continue;
                }

                if (c == '\\' && i + 1 < line.Length)
                {
                    switch (line[i + 1])
                    {
                        case 'n': value.Add((byte)'\n'); break;
                        case 'r': value.Add((byte)'\r'); break;
                        case 't': value.Add((byte)'\t'); break;
                        case 'b': value.Add((byte)'\b'); break;
                        case 'a': value.Add(0x07); break;
                        default:
                            // Any other escape yields the literal character, which may be
                            // non-ASCII, so let AppendCharacter do the UTF-8 encoding.
                            int escaped = i + 1;
                            AppendCharacter(line, ref escaped, value);
                            i = escaped;
                            continue;
                    }

                    i += 2;
                    continue;
                }

                if (c == '"')
                {
                    if (!IsClosingQuoteAllowed(line, i))
                    {
                        errorPosition = i + 1;
                        return false;
                    }

                    i++;
                    return true;
                }

                AppendCharacter(line, ref i, value);
                continue;
            }

            if (inSingleQuotes)
            {
                if (c == '\\' && i + 1 < line.Length && line[i + 1] == '\'')
                {
                    value.Add((byte)'\'');
                    i += 2;
                    continue;
                }

                if (c == '\'')
                {
                    if (!IsClosingQuoteAllowed(line, i))
                    {
                        errorPosition = i + 1;
                        return false;
                    }

                    i++;
                    return true;
                }

                AppendCharacter(line, ref i, value);
                continue;
            }

            switch (c)
            {
                case ' ':
                case '\n':
                case '\r':
                case '\t':
                    return true;

                case '"':
                    inDoubleQuotes = true;
                    i++;
                    continue;

                case '\'':
                    inSingleQuotes = true;
                    i++;
                    continue;

                default:
                    if (char.IsWhiteSpace(c))
                    {
                        return true;
                    }

                    AppendCharacter(line, ref i, value);
                    continue;
            }
        }
    }

    /// <summary>A closing quote must be followed by whitespace or end of line.</summary>
    private static bool IsClosingQuoteAllowed(string line, int quoteIndex) =>
        quoteIndex + 1 >= line.Length || char.IsWhiteSpace(line[quoteIndex + 1]);

    /// <summary>Appends one character as UTF-8, keeping surrogate pairs intact.</summary>
    private static void AppendCharacter(string line, ref int i, List<byte> value)
    {
        int length = 1;
        if (char.IsHighSurrogate(line[i]) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1]))
        {
            length = 2;
        }

        Span<byte> encoded = stackalloc byte[4];
        int written = Encoding.UTF8.GetBytes(line.AsSpan(i, length), encoded);
        for (int b = 0; b < written; b++)
        {
            value.Add(encoded[b]);
        }

        i += length;
    }

    /// <summary>
    /// Recognises a leading repeat count. Quoting is not considered, because redis-cli tests the
    /// token's value after unquoting — so <c>"3" PING</c> repeats too.
    /// </summary>
    private static bool TryReadRepeatCount(InputToken token, out long count)
    {
        count = 0;
        if (token.Value.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < token.Value.Length; i++)
        {
            byte b = token.Value[i];

            // A leading '-' is still "numeric"; it is then rejected as a count below 1.
            if (b == (byte)'-' && i == 0 && token.Value.Length > 1)
            {
                continue;
            }

            if (b is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
        }

        return long.TryParse(Encoding.ASCII.GetString(token.Value), out count);
    }

    private static bool IsHexDigit(char c) =>
        c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => c - 'A' + 10,
    };
}

public enum InputTokenKind
{
    Unquoted,
    DoubleQuoted,
    SingleQuoted,
}

/// <summary>One argument, with its span in the original line so it can be highlighted.</summary>
public sealed record InputToken(byte[] Value, int Start, int Length, InputTokenKind Kind)
{
    public int End => Start + Length;

    /// <summary>The token decoded as UTF-8, for metadata lookups and display.</summary>
    public string Text => Encoding.UTF8.GetString(Value);
}

/// <summary>The result of parsing one line of REPL input.</summary>
/// <remarks>
/// A class rather than a record, so <see cref="Arguments"/> can memoize. Record equality compares
/// every instance field including private ones, which would make two identical commands unequal
/// once one of them had been asked for its arguments — and nothing here wants value semantics
/// anyway, since <see cref="Tokens"/> holds byte arrays that compare by reference.
/// </remarks>
public sealed class ParsedCommand
{
    private IReadOnlyList<InputToken>? _arguments;

    public static ParsedCommand Empty { get; } = new()
    {
        Repeat = 1,
        Tokens = [],
        FirstArgumentIndex = 0,
    };

    public required long Repeat { get; init; }

    /// <summary>Every token on the line, including a leading repeat count.</summary>
    public required IReadOnlyList<InputToken> Tokens { get; init; }

    /// <summary>Index into <see cref="Tokens"/> at which the command itself starts.</summary>
    public required int FirstArgumentIndex { get; init; }

    /// <summary>The per-command decode chain from a trailing <c>| chain</c>, if any.</summary>
    public CodecChain? Decode { get; init; }

    /// <summary>The destination from a trailing <c>&gt; file</c>, if any.</summary>
    public string? OutputFile { get; init; }

    public string? Error { get; init; }

    public int ErrorPosition { get; init; } = -1;

    public bool IsError => Error is not null;

    public bool IsEmpty => Error is null && Tokens.Count - FirstArgumentIndex <= 0;

    /// <summary>The command and its arguments, with any repeat prefix removed.</summary>
    /// <remarks>
    /// ReplSession reads this several times per execution, and once per iteration of a repeat
    /// count on top — so building the trimmed list every time meant <c>100 ZADD …</c> allocated a
    /// few hundred of them. Without a repeat prefix there is nothing to trim and the token list is
    /// handed straight back.
    /// </remarks>
    public IReadOnlyList<InputToken> Arguments =>
        _arguments ??= FirstArgumentIndex == 0 ? Tokens : [.. Tokens.Skip(FirstArgumentIndex)];

    /// <summary>The command name, upper-cased for metadata lookup; empty when there is none.</summary>
    public string CommandName =>
        Tokens.Count > FirstArgumentIndex ? Tokens[FirstArgumentIndex].Text.ToUpperInvariant() : "";

    internal static ParsedCommand Failed(string error, int position) => new()
    {
        Repeat = 1,
        Tokens = [],
        FirstArgumentIndex = 0,
        Error = error,
        ErrorPosition = position,
    };
}
