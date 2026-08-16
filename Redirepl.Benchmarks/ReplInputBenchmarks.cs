using BenchmarkDotNet.Attributes;
using PrettyPrompt.Completion;
using PrettyPrompt.Documents;
using PrettyPrompt.Highlighting;
using Redirepl.Metadata;
using Redirepl.Repl;

namespace Redirepl.Benchmarks;

/// <summary>
/// The work done between one keystroke and the next: tokenizing the line, locating the caret, and
/// the three PrettyPrompt callbacks that run off the result.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here is anywhere near a bottleneck in wall-clock terms — lines are short and a human
/// types slowly. The number to watch is <b>allocations per keystroke</b>: each callback rebuilds a
/// <c>CaretContext</c> from scratch, which re-tokenizes the whole line, and every token allocates a
/// <c>List&lt;byte&gt;</c> plus the array it is copied into. <see cref="Keystroke"/> is the honest
/// unit, since that is what actually happens per key.
/// </para>
/// <para>
/// The command table is the compiled-in snapshot rather than a live <c>COMMAND DOCS</c> reply, so
/// the numbers do not depend on a server.
/// </para>
/// </remarks>
[MemoryDiagnoser]
public class ReplInputBenchmarks
{
    private const string ShortLine = "GET user:1000";

    private const string TypicalLine =
        "SET session:9f2c1a \"{\\\"user\\\":42,\\\"roles\\\":[\\\"admin\\\"]}\" EX 3600 NX";

    private const string LongLine =
        "ZADD leaderboard:global GT CH 1500 \"player one\" 1490 \"player two\" 1485 " +
        "\"player three\" 1470 \"player four\" 1455 \"player five\"";

    /// <summary>
    /// A leading repeat count shifts the command right by one, which is the only case where
    /// <see cref="ParsedCommand.Arguments"/> has to build a new list rather than hand back the
    /// token list it already has. Without this shape that benchmark measures nothing.
    /// </summary>
    private const string RepeatedLine = "100 ZADD leaderboard:global GT CH 1500 \"player one\" 1490 \"player two\"";

    /// <summary>
    /// Distinct lines of the same shape, cycled through by the callback benchmarks.
    /// </summary>
    /// <remarks>
    /// Load-bearing. <see cref="RedireplPromptCallbacks"/> memoizes the tokens of the line it last
    /// saw, and BenchmarkDotNet invokes a method thousands of times with the same arguments — so
    /// handing it one fixed string would measure a permanent cache hit and report a saving that
    /// does not exist. Rotating means every invocation is a line the memo has not seen, which is
    /// what a key press actually is: one miss, then four hits across the callbacks.
    /// </remarks>
    private string[] _variants = [];
    private int _next;

    private BenchmarkPromptCallbacks _callbacks = null!;

    [Params("short", "typical", "long", "repeat")]
    public string Line { get; set; } = "typical";

    private string Text { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        Text = Line switch
        {
            "short" => ShortLine,
            "long" => LongLine,
            "repeat" => RepeatedLine,
            _ => TypicalLine,
        };

        // Same length and token count, different bytes, so rotating does not change the work.
        _variants = [.. Enumerable.Range(0, 16).Select(i => Text.Replace('0', (char)('0' + (i % 10))))];

        // A line shape with no '0' in it would produce sixteen identical variants and quietly turn
        // these benchmarks back into a measurement of the memo hitting every time.
        if (_variants.Distinct(StringComparer.Ordinal).Count() < 10)
        {
            throw new InvalidOperationException(
                $"The '{Line}' line does not vary across rotations, so the callback benchmarks " +
                "would measure a permanent cache hit. Give it some digits.");
        }

        _callbacks = new BenchmarkPromptCallbacks(new BenchmarkReplContext());
    }

    /// <summary>The next unseen line, standing in for the text after one more key press.</summary>
    private string NextLine()
    {
        string line = _variants[_next];
        _next = (_next + 1) & 15;
        return line;
    }

    [Benchmark(Description = "InputParser.Parse (per submitted line)")]
    public ParsedCommand Parse() => InputParser.Parse(Text);

    [Benchmark(Description = "TokenizeForEditing")]
    public IReadOnlyList<InputToken> Tokenize() => InputParser.TokenizeForEditing(Text);

    [Benchmark(Description = "CaretContext.Create")]
    public int CaretContextCreate() => CaretContext.Create(Text, Text.Length).ArgumentIndex;

    [Benchmark(Description = "Highlight callback")]
    public async Task<IReadOnlyCollection<FormatSpan>> Highlight() =>
        await _callbacks.HighlightAsync(NextLine());

    /// <summary>
    /// Everything PrettyPrompt drives for one key press: highlight the line, work out the span a
    /// completion would replace, offer completions, and refresh the overload pane. Four independent
    /// <c>CaretContext.Create</c> calls, and so four tokenizations of the same text.
    /// </summary>
    [Benchmark(Description = "Full keystroke (highlight + span + completions + overloads)")]
    public async Task<int> Keystroke()
    {
        string text = NextLine();
        int caret = text.Length;

        IReadOnlyCollection<FormatSpan> spans = await _callbacks.HighlightAsync(text);
        TextSpan span = await _callbacks.SpanToReplaceAsync(text, caret);
        IReadOnlyList<CompletionItem> completions = await _callbacks.CompletionsAsync(text, caret, span);
        (IReadOnlyList<OverloadItem> overloads, _) = await _callbacks.OverloadsAsync(text, caret);

        return spans.Count + completions.Count + overloads.Count;
    }

    /// <summary>
    /// Reads <see cref="ParsedCommand.Arguments"/> the way ReplSession does — once to build the
    /// command and again to track state, per repeat iteration.
    /// </summary>
    [Benchmark(Description = "ParsedCommand.Arguments, read 4x")]
    public int RepeatedArgumentAccess()
    {
        ParsedCommand parsed = InputParser.Parse(Text);
        return parsed.Arguments.Count
             + parsed.Arguments.Count
             + parsed.Arguments.Count
             + parsed.Arguments.Count;
    }

    /// <summary>Exposes the protected PrettyPrompt callbacks so they can be driven directly.</summary>
    private sealed class BenchmarkPromptCallbacks(IReplContext context) : RedireplPromptCallbacks(context)
    {
        public Task<IReadOnlyCollection<FormatSpan>> HighlightAsync(string text) =>
            HighlightCallbackAsync(text, CancellationToken.None);

        public Task<TextSpan> SpanToReplaceAsync(string text, int caret) =>
            GetSpanToReplaceByCompletionAsync(text, caret, CancellationToken.None);

        public Task<IReadOnlyList<CompletionItem>> CompletionsAsync(string text, int caret, TextSpan span) =>
            GetCompletionItemsAsync(text, caret, span, CancellationToken.None);

        public Task<(IReadOnlyList<OverloadItem>, int)> OverloadsAsync(string text, int caret) =>
            GetOverloadsAsync(text, caret, CancellationToken.None);
    }

    private sealed class BenchmarkReplContext : IReplContext
    {
        public CommandTable Commands => EmbeddedCommands.Commands;

        public bool ShowHints => true;

        public string DocumentationBaseUrl => "https://redis.io/commands";
    }
}
