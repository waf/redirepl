namespace Redirepl.Rendering;

/// <summary>The reply format selected on the command line (DESIGN.md §7).</summary>
public enum OutputFormat
{
    /// <summary>The human-readable redis-cli layout (<c>--no-raw</c>, and the default on a terminal).</summary>
    Tty,

    /// <summary>Bare payload bytes (<c>--raw</c>, and the default when stdout is redirected).</summary>
    Raw,

    /// <summary><c>--json</c>: one JSON document per reply.</summary>
    Json,

    /// <summary><c>--quoted-json</c>: as <see cref="Json"/>, with payloads repr-escaped to ASCII first.</summary>
    QuotedJson,

    /// <summary><c>--csv</c>: one comma-separated line per reply.</summary>
    Csv,
}
