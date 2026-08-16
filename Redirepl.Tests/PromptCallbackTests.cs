using PrettyPrompt.Completion;
using PrettyPrompt.Consoles;
using PrettyPrompt.Documents;
using PrettyPrompt.Highlighting;
using Redirepl.Metadata;
using Redirepl.Repl;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Drives <see cref="RedireplPromptCallbacks"/> directly against a live <c>COMMAND DOCS</c> load,
/// which is the testing approach DESIGN.md §12 calls for — no terminal emulation needed.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class PromptCallbackTests(RedisFixture redis) : IAsyncLifetime
{
    private TestCallbacks _callbacks = null!;
    private TestReplContext _context = null!;

    public async Task InitializeAsync()
    {
        if (RedisAvailability.SkipReason is not null)
        {
            return;
        }

        IReadOnlyList<CommandInfo>? commands = await CommandDocs.LoadAsync(redis.Connection, CancellationToken.None);
        _context = new TestReplContext { Commands = CommandTable.Create(commands!) };
        _callbacks = new TestCallbacks(_context);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [RedisFact]
    public async Task Completes_command_names_at_the_start_of_a_line()
    {
        IReadOnlyList<string> items = await CompleteAsync("GETR");

        Assert.Contains("GETRANGE", items);
        Assert.All(items, i => Assert.StartsWith("GETR", i));
    }

    [RedisFact]
    public async Task Completion_is_case_insensitive_on_input()
    {
        Assert.Contains("GETRANGE", await CompleteAsync("getr"));
    }

    [RedisFact]
    public async Task An_empty_line_offers_every_command()
    {
        Assert.Equal(_context.Commands.Count, (await CompleteAsync("")).Count);
    }

    [RedisFact]
    public async Task Meta_commands_complete_from_a_colon()
    {
        IReadOnlyList<string> items = await CompleteAsync(":");

        Assert.Contains(":help", items);
        Assert.Contains(":set", items);
        Assert.DoesNotContain("GET", items);
    }

    [RedisFact]
    public async Task Container_commands_complete_to_their_subcommands()
    {
        IReadOnlyList<string> items = await CompleteAsync("CLIENT ");

        Assert.Contains("LIST", items);
        Assert.Contains("GETNAME", items);
        Assert.DoesNotContain("CLIENT|LIST", items);
    }

    [RedisFact]
    public async Task Subcommand_completion_filters_by_prefix()
    {
        IReadOnlyList<string> items = await CompleteAsync("CLIENT GETN");

        Assert.Contains("GETNAME", items);
        Assert.All(items, i => Assert.StartsWith("GETN", i, StringComparison.OrdinalIgnoreCase));
    }

    [RedisFact]
    public async Task Argument_positions_offer_the_commands_keyword_options()
    {
        IReadOnlyList<string> items = await CompleteAsync("SET k v ");

        Assert.Contains("NX", items);
        Assert.Contains("XX", items);
        Assert.Contains("EX", items);
        Assert.Contains("KEEPTTL", items);
        Assert.DoesNotContain("GETRANGE", items);
    }

    [RedisFact]
    public async Task Keyword_completion_filters_by_prefix_and_skips_ones_already_typed()
    {
        Assert.Equal(["NX"], await CompleteAsync("SET k v N"));

        IReadOnlyList<string> afterNx = await CompleteAsync("SET k v NX ");
        Assert.DoesNotContain("NX", afterNx);
        Assert.Contains("XX", afterNx);
    }

    [RedisFact]
    public async Task A_repeat_prefix_shifts_the_command_position()
    {
        Assert.Contains("GETRANGE", await CompleteAsync("5 GETR"));
        Assert.Contains("NX", await CompleteAsync("5 SET k v "));
    }

    [RedisFact]
    public async Task The_replaced_span_covers_a_whole_key_including_punctuation()
    {
        // Redis keys contain ':' and '-' constantly; default word splitting would break them.
        const string text = "GET my:key-1";
        TextSpan span = await _callbacks.SpanToReplaceAsync(text, text.Length);

        Assert.Equal(4, span.Start);
        Assert.Equal("my:key-1".Length, span.Length);
    }

    [RedisFact]
    public async Task Overloads_show_the_syntax_and_track_the_argument_under_the_caret()
    {
        (IReadOnlyList<OverloadItem> items, int index) = await _callbacks.OverloadsAsync("SET k ", 6);

        OverloadItem item = Assert.Single(items);
        Assert.StartsWith("SET key value", item.Signature.Text);
        Assert.Contains("Sets the string value", item.Summary.Text);

        // Caret is on the second argument (value).
        Assert.Equal(1, index);
        Assert.Equal("key", item.Parameters[0].Name);
    }

    [RedisFact]
    public async Task Overloads_resolve_a_subcommand()
    {
        (IReadOnlyList<OverloadItem> items, _) = await _callbacks.OverloadsAsync("CLIENT SETNAME x", 16);

        Assert.StartsWith("CLIENT SETNAME", Assert.Single(items).Signature.Text);
    }

    [RedisFact]
    public async Task Overloads_are_suppressed_when_hints_are_off()
    {
        _context.ShowHints = false;
        try
        {
            (IReadOnlyList<OverloadItem> items, _) = await _callbacks.OverloadsAsync("SET k ", 6);
            Assert.Empty(items);
        }
        finally
        {
            _context.ShowHints = true;
        }
    }

    [RedisFact]
    public async Task Overloads_are_empty_for_an_unknown_command()
    {
        (IReadOnlyList<OverloadItem> items, _) = await _callbacks.OverloadsAsync("NOSUCHCOMMAND x", 15);

        Assert.Empty(items);
    }

    [RedisFact]
    public async Task Highlighting_marks_known_and_unknown_commands()
    {
        FormatSpan known = Assert.Single(await HighlightAsync("GET"));
        Assert.Equal(AnsiColor.Green, known.Formatting.Foreground);

        FormatSpan unknown = Assert.Single(await HighlightAsync("NOSUCHCOMMAND"));
        Assert.Equal(AnsiColor.Red, unknown.Formatting.Foreground);
    }

    [RedisFact]
    public async Task Highlighting_colours_quoted_strings_numbers_and_option_tokens()
    {
        IReadOnlyList<FormatSpan> spans = [.. await HighlightAsync("SET k \"a b\" EX 60")];

        Assert.Equal(AnsiColor.Green, spans[0].Formatting.Foreground);   // SET
        Assert.Equal(AnsiColor.Yellow, spans[1].Formatting.Foreground);  // "a b"
        Assert.Equal(AnsiColor.Magenta, spans[2].Formatting.Foreground); // EX
        Assert.Equal(AnsiColor.Cyan, spans[3].Formatting.Foreground);    // 60
    }

    [RedisFact]
    public async Task Highlighting_treats_a_repeat_prefix_as_a_number_and_still_finds_the_command()
    {
        IReadOnlyList<FormatSpan> spans = [.. await HighlightAsync("5 GET k")];

        Assert.Equal(AnsiColor.Cyan, spans[0].Formatting.Foreground);
        Assert.Equal(AnsiColor.Green, spans[1].Formatting.Foreground);
    }

    [RedisFact]
    public async Task Enter_inserts_a_newline_only_while_a_quote_is_unbalanced()
    {
        KeyPress enter = new(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));

        KeyPress unbalanced = await _callbacks.TransformAsync("SET k \"unfinished", 17, enter);
        Assert.True(unbalanced.ConsoleKeyInfo.Modifiers.HasFlag(ConsoleModifiers.Shift));

        KeyPress balanced = await _callbacks.TransformAsync("SET k \"done\"", 12, enter);
        Assert.Equal(0, (int)balanced.ConsoleKeyInfo.Modifiers);
    }

    [Fact]
    public void NewLineKey_matches_PrettyPrompts_newline_binding()
    {
        // TransformKeyPressAsync swaps Enter for this key press to insert a newline instead of
        // submitting, which only works while it matches the binding PrettyPrompt actually uses.
        Assert.True(new PrettyPrompt.KeyBindings().NewLine.Matches(RedireplPromptCallbacks.NewLineKey));

        // And it must not be a submit key, or an unbalanced quote would still submit.
        Assert.False(new PrettyPrompt.KeyBindings().SubmitPrompt.Matches(RedireplPromptCallbacks.NewLineKey));
    }

    [RedisFact]
    public void The_documentation_pane_summarises_a_command()
    {
        string text = RedireplPromptCallbacks.DescribeCommand(_context.Commands.Find("SET")!).Text ?? "";

        Assert.StartsWith("SET key value", text);
        Assert.Contains("since 1.0.0", text);
        Assert.Contains("group string", text);
    }

    private async Task<IReadOnlyList<string>> CompleteAsync(string text)
    {
        IReadOnlyList<CompletionItem> items = await _callbacks.CompletionsAsync(text, text.Length);
        return [.. items.Select(i => i.ReplacementText)];
    }

    private Task<IReadOnlyCollection<FormatSpan>> HighlightAsync(string text) => _callbacks.HighlightAsync(text);

    private sealed class TestReplContext : IReplContext
    {
        public CommandTable Commands { get; set; } = CommandTable.Empty;

        public bool ShowHints { get; set; } = true;

        public string DocumentationBaseUrl => "https://redis.io/commands";
    }

    /// <summary>Exposes the protected callback surface so tests can drive it.</summary>
    private sealed class TestCallbacks(IReplContext context) : RedireplPromptCallbacks(context)
    {
        public Task<IReadOnlyList<CompletionItem>> CompletionsAsync(string text, int caret) =>
            GetCompletionItemsAsync(text, caret, new TextSpan(caret, 0), CancellationToken.None);

        public Task<(IReadOnlyList<OverloadItem>, int)> OverloadsAsync(string text, int caret) =>
            GetOverloadsAsync(text, caret, CancellationToken.None);

        public Task<IReadOnlyCollection<FormatSpan>> HighlightAsync(string text) =>
            HighlightCallbackAsync(text, CancellationToken.None);

        public Task<TextSpan> SpanToReplaceAsync(string text, int caret) =>
            GetSpanToReplaceByCompletionAsync(text, caret, CancellationToken.None);

        public Task<KeyPress> TransformAsync(string text, int caret, KeyPress keyPress) =>
            TransformKeyPressAsync(text, caret, keyPress, CancellationToken.None);
    }
}
