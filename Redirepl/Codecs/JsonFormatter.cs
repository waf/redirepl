using System.Buffers;
using System.Text.Json;

namespace Redirepl.Codecs;

/// <summary>
/// Validates and re-indents JSON in one pass over a <see cref="Utf8JsonReader"/> (DESIGN.md §9.1).
/// </summary>
/// <remarks>
/// <para>
/// Formatting is <em>atomic</em>: it renders into a scratch buffer and only copies to the real
/// output on success. That is what makes §9.1's fallback work — on invalid JSON nothing has been
/// written, so the caller can show the previous stage's bytes instead. A streaming formatter would
/// have already emitted a partial document before discovering the input was not JSON.
/// </para>
/// <para>
/// The cost is that the whole value must fit in <see cref="MaxInputBytes"/>. DESIGN.md §9.1
/// anticipated a spill-to-temp-file buffer here, but spilling buys nothing once atomicity is
/// required, and pretty-printing 64 MB of JSON to a terminal is not a real use case: past the
/// budget the formatter declines and the caller falls back to raw with a diagnostic.
/// </para>
/// <para>
/// Indentation is emitted directly rather than via <see cref="Utf8JsonWriter"/>, because that
/// writer forces a choice redirepl should not make: its typed <c>Write*Value</c> methods indent but
/// rewrite content (numbers are round-tripped through <c>double</c>, and every encoder escapes
/// supplementary-plane characters, so an emoji comes back as <c>🎉</c>), while
/// <c>WriteRawValue</c> preserves content but emits no indentation at all. Token bytes are
/// therefore copied verbatim: this reformats whitespace and nothing else, which is what a client
/// built around raw fidelity should do.
/// </para>
/// </remarks>
public static class JsonFormatter
{
    /// <summary>Largest payload the formatter will attempt. 64 MiB, per DESIGN.md §9.1.</summary>
    public const long MaxInputBytes = 64L * 1024 * 1024;

    private const int IndentWidth = 2;

    /// <summary>
    /// Validates <paramref name="input"/> and writes it to <paramref name="output"/>, either
    /// pretty-printed (for display) or minified (for <c>--encode json</c>).
    /// </summary>
    /// <returns>False when the input is not valid JSON or is too large; nothing is written then.</returns>
    public static bool TryFormat(
        in ReadOnlySequence<byte> input,
        IBufferWriter<byte> output,
        out string error,
        bool indented = true)
    {
        if (input.Length > MaxInputBytes)
        {
            error = $"value is {input.Length:N0} bytes, above the {MaxInputBytes:N0} byte JSON formatting limit";
            return false;
        }

        var scratch = new ArrayBufferWriter<byte>((int)Math.Max(256, input.Length));

        try
        {
            Copy(input, scratch, indented);
        }
        catch (JsonException ex)
        {
            error = Describe(ex);
            return false;
        }

        output.Write(scratch.WrittenSpan);
        error = "";
        return true;
    }

    private static void Copy(in ReadOnlySequence<byte> input, IBufferWriter<byte> output, bool indented)
    {
        var reader = new Utf8JsonReader(input, isFinalBlock: true, state: default);
        var emitter = new JsonEmitter(output, indented);

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    emitter.StartContainer((byte)'{');
                    break;

                case JsonTokenType.EndObject:
                    emitter.EndContainer((byte)'}');
                    break;

                case JsonTokenType.StartArray:
                    emitter.StartContainer((byte)'[');
                    break;

                case JsonTokenType.EndArray:
                    emitter.EndContainer((byte)']');
                    break;

                case JsonTokenType.PropertyName:
                    emitter.PropertyName(TokenBytes(ref reader));
                    break;

                case JsonTokenType.String:
                    emitter.QuotedValue(TokenBytes(ref reader));
                    break;

                case JsonTokenType.Number:
                    emitter.Value(TokenBytes(ref reader));
                    break;

                case JsonTokenType.True:
                    emitter.Value("true"u8);
                    break;

                case JsonTokenType.False:
                    emitter.Value("false"u8);
                    break;

                case JsonTokenType.Null:
                    emitter.Value("null"u8);
                    break;
            }
        }
    }

    /// <summary>The token's raw source bytes; for strings this excludes the surrounding quotes.</summary>
    private static ReadOnlySpan<byte> TokenBytes(scoped ref Utf8JsonReader reader) =>
        reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan;

    private static string Describe(JsonException exception)
    {
        string message = exception.Message;

        // Trim the framework's trailing " Path: $ | LineNumber: 0 | BytePositionInLine: 3."
        // detail — which appears with or without the Path segment — and restate the position
        // more compactly.
        foreach (string marker in new[] { " Path:", " LineNumber:" })
        {
            int index = message.IndexOf(marker, StringComparison.Ordinal);
            if (index > 0)
            {
                message = message[..index];
                break;
            }
        }

        return exception.LineNumber is { } line && exception.BytePositionInLine is { } column
            ? $"{message.TrimEnd()} (line {line + 1}, byte {column})"
            : message.TrimEnd();
    }

    /// <summary>Emits JSON structure and indentation while copying token content verbatim.</summary>
    private sealed class JsonEmitter(IBufferWriter<byte> output, bool indented)
    {
        private readonly IBufferWriter<byte> _output = output;
        private readonly bool _indented = indented;

        /// <summary>Whether each open container has emitted an item yet, indexed by depth.</summary>
        private readonly List<bool> _hasItems = [];

        private int _depth;
        private bool _afterPropertyName;

        public void StartContainer(byte open)
        {
            BeforeValue();
            WriteByte(open);

            if (_hasItems.Count == _depth)
            {
                _hasItems.Add(false);
            }
            else
            {
                _hasItems[_depth] = false;
            }

            _depth++;
        }

        public void EndContainer(byte close)
        {
            _depth--;
            if (_hasItems[_depth])
            {
                NewLineIndent(_depth);
            }

            WriteByte(close);
        }

        public void PropertyName(ReadOnlySpan<byte> name)
        {
            Separate();
            WriteQuoted(name);
            WriteByte((byte)':');
            if (_indented)
            {
                WriteByte((byte)' ');
            }

            _afterPropertyName = true;
        }

        public void Value(ReadOnlySpan<byte> raw)
        {
            BeforeValue();
            _output.Write(raw);
        }

        public void QuotedValue(ReadOnlySpan<byte> raw)
        {
            BeforeValue();
            WriteQuoted(raw);
        }

        private void BeforeValue()
        {
            if (_afterPropertyName)
            {
                // The separator and indentation were emitted with the property name.
                _afterPropertyName = false;
                return;
            }

            if (_depth > 0)
            {
                Separate();
            }
        }

        private void Separate()
        {
            if (_hasItems[_depth - 1])
            {
                WriteByte((byte)',');
            }

            _hasItems[_depth - 1] = true;
            NewLineIndent(_depth);
        }

        private void NewLineIndent(int depth)
        {
            if (!_indented)
            {
                return;
            }

            int width = depth * IndentWidth;
            Span<byte> span = _output.GetSpan(width + 1);
            span[0] = (byte)'\n';
            span.Slice(1, width).Fill((byte)' ');
            _output.Advance(width + 1);
        }

        private void WriteQuoted(ReadOnlySpan<byte> raw)
        {
            WriteByte((byte)'"');
            _output.Write(raw);
            WriteByte((byte)'"');
        }

        private void WriteByte(byte value)
        {
            Span<byte> span = _output.GetSpan(1);
            span[0] = value;
            _output.Advance(1);
        }
    }
}
