using Redirepl.Protocol;

namespace Redirepl.Rendering;

/// <summary>Builds the renderer for a resolved <see cref="OutputFormat"/> (DESIGN.md §7).</summary>
public static class ReplyRenderer
{
    public static IRespVisitor Create(
        OutputFormat format,
        OutputSink sink,
        bool colors,
        byte[] multiBulkDelimiter,
        byte[] commandDelimiter) => format switch
        {
            OutputFormat.Raw => new RawRenderer(sink, multiBulkDelimiter, commandDelimiter),
            OutputFormat.Json => new JsonRenderer(sink, quotedAscii: false),
            OutputFormat.QuotedJson => new JsonRenderer(sink, quotedAscii: true),
            OutputFormat.Csv => new CsvRenderer(sink),
            _ => new TtyRenderer(sink, colors),
        };
}
