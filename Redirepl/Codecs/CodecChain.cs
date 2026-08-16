namespace Redirepl.Codecs;

/// <summary>The terminal presenter at the end of a chain (DESIGN.md §9.1).</summary>
public enum CodecFormatter
{
    /// <summary>Render the bytes as an ordinary bulk string — quoted and escaped on a terminal.</summary>
    Raw,

    /// <summary>Render the bytes verbatim as text, unquoted and multi-line.</summary>
    Utf8,

    /// <summary>Validate and pretty-print as JSON.</summary>
    Json,

    /// <summary>Render the bytes as hexadecimal.</summary>
    Hex,
}

/// <summary>
/// A parsed codec chain: zero or more byte transforms plus at most one terminal formatter
/// (DESIGN.md §9.1). The same grammar is used for <c>--decode</c>, <c>--encode</c> and the REPL's
/// <c>| chain</c> suffix.
/// </summary>
public sealed class CodecChain
{
    private CodecChain(string spec, IReadOnlyList<ICodec> transforms, CodecFormatter formatter, bool isAuto)
    {
        Spec = spec;
        Transforms = transforms;
        Formatter = formatter;
        IsAuto = isAuto;
    }

    /// <summary>Sniff the content instead of following a fixed chain.</summary>
    public static CodecChain Auto { get; } = new("auto", [], CodecFormatter.Raw, isAuto: true);

    /// <summary>The chain as the user wrote it, for diagnostics.</summary>
    public string Spec { get; }

    public IReadOnlyList<ICodec> Transforms { get; }

    public CodecFormatter Formatter { get; }

    public bool IsAuto { get; }

    /// <summary>True when the chain would leave the payload untouched.</summary>
    public bool IsIdentity => !IsAuto && Transforms.Count == 0 && Formatter == CodecFormatter.Raw;

    public static bool TryParse(string spec, out CodecChain chain, out string error)
    {
        chain = Auto;
        error = "";

        if (string.IsNullOrWhiteSpace(spec))
        {
            error = "Empty codec chain.";
            return false;
        }

        string[] parts = spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            error = "Empty codec chain.";
            return false;
        }

        if (parts.Length == 1 && string.Equals(parts[0], "auto", StringComparison.OrdinalIgnoreCase))
        {
            chain = Auto;
            return true;
        }

        if (parts.Any(p => string.Equals(p, "auto", StringComparison.OrdinalIgnoreCase)))
        {
            error = "'auto' cannot be combined with other codecs.";
            return false;
        }

        var transforms = new List<ICodec>();
        CodecFormatter formatter = CodecFormatter.Raw;
        bool hasFormatter = false;

        for (int i = 0; i < parts.Length; i++)
        {
            string name = parts[i];
            bool isLast = i == parts.Length - 1;

            // `hex` is both a transform (hex text -> bytes) and a formatter (bytes -> hex text).
            // It reads as the formatter only in the final position, so `--decode hex` shows hex
            // while `--decode hex,gzip` decodes hex first.
            if (isLast && TryParseFormatter(name, out CodecFormatter parsed))
            {
                formatter = parsed;
                hasFormatter = true;
                continue;
            }

            if (CodecRegistry.Find(name) is { } codec)
            {
                transforms.Add(codec);
                continue;
            }

            error = TryParseFormatter(name, out _)
                ? $"'{name}' is a formatter, so it must come last in the chain."
                : $"Unknown codec '{name}'. Known: {string.Join(", ", CodecRegistry.TransformNames)}, " +
                  $"{string.Join(", ", CodecRegistry.FormatterNames)}, auto.";
            return false;
        }

        _ = hasFormatter;
        chain = new CodecChain(spec, transforms, formatter, isAuto: false);
        return true;
    }

    public static CodecChain Parse(string spec) =>
        TryParse(spec, out CodecChain chain, out string error) ? chain : throw new FormatException(error);

    /// <summary>
    /// True when every comma-separated segment names a codec, which is how the REPL tells a
    /// trailing <c>| gzip,json</c> from an ordinary <c>|</c> argument (DESIGN.md §9.3).
    /// </summary>
    public static bool LooksLikeChain(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return false;
        }

        string[] parts = spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts.All(CodecRegistry.IsKnownName);
    }

    private static bool TryParseFormatter(string name, out CodecFormatter formatter)
    {
        switch (name.ToLowerInvariant())
        {
            case "json":
                formatter = CodecFormatter.Json;
                return true;
            case "utf8":
                formatter = CodecFormatter.Utf8;
                return true;
            case "hex":
                formatter = CodecFormatter.Hex;
                return true;
            case "raw":
                formatter = CodecFormatter.Raw;
                return true;
            default:
                formatter = CodecFormatter.Raw;
                return false;
        }
    }

    public override string ToString() => Spec;
}
