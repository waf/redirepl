using System.Diagnostics;
using PrettyPrompt;
using PrettyPrompt.Completion;
using PrettyPrompt.Consoles;
using PrettyPrompt.Documents;
using PrettyPrompt.Highlighting;
using Redirepl.Metadata;

namespace Redirepl.Repl;

/// <summary>
/// PrettyPrompt integration: completions, the overload pane, syntax highlighting and key bindings
/// (DESIGN.md §8.2).
/// </summary>
/// <remarks>
/// Everything is driven by the live <see cref="CommandTable"/>, so module commands and
/// server-specific commands autocomplete without a redirepl release.
/// </remarks>
public class RedireplPromptCallbacks : PromptCallbacks
{
    /// <summary>
    /// The key press substituted for Enter when the line must not be submitted yet. Must match
    /// PrettyPrompt's newline binding, which <c>NewLineKey_matches_PrettyPrompts_newline_binding</c>
    /// asserts.
    /// </summary>
    internal static readonly ConsoleKeyInfo NewLineKey = new('\r', ConsoleKey.Enter, shift: true, alt: false, control: false);

    private static readonly ConsoleFormat CommandKnown = new(AnsiColor.Green);
    private static readonly ConsoleFormat CommandUnknown = new(AnsiColor.Red);
    private static readonly ConsoleFormat QuotedString = new(AnsiColor.Yellow);
    private static readonly ConsoleFormat Number = new(AnsiColor.Cyan);
    private static readonly ConsoleFormat OptionToken = new(AnsiColor.Magenta);
    private static readonly ConsoleFormat MetaCommandFormat = new(AnsiColor.BrightBlack);
    private static readonly ConsoleFormat Dim = new(AnsiColor.BrightBlack);
    private static readonly ConsoleFormat Heading = new(AnsiColor.BrightWhite, Bold: true);

    private readonly IReplContext _context;

    /// <summary>The most recently tokenized line; see <see cref="Caret"/>.</summary>
    private TokenizedLine? _lastLine;

    public RedireplPromptCallbacks(IReplContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <summary>
    /// Locates the caret, reusing the tokens from the last call when the line has not changed.
    /// </summary>
    /// <remarks>
    /// PrettyPrompt fires four callbacks for one key press — highlight, span-to-replace,
    /// completions, overloads — and highlight needs a context of its own on top, so the same line
    /// used to be tokenized five times per keystroke. Tokenizing allocates a list and an array per
    /// token, which made typing the single largest source of garbage in the process.
    /// <para>
    /// The cache is one entry and is only ever replaced wholesale, so a concurrent call can at
    /// worst recompute; there is nothing to corrupt.
    /// </para>
    /// </remarks>
    private CaretContext Caret(string text, int caret)
    {
        TokenizedLine? line = _lastLine;
        if (line is null || !string.Equals(line.Text, text, StringComparison.Ordinal))
        {
            line = new TokenizedLine(text, InputParser.TokenizeForEditing(text));
            _lastLine = line;
        }

        return CaretContext.Create(line.Tokens, caret);
    }

    private sealed record TokenizedLine(string Text, IReadOnlyList<InputToken> Tokens);

    /// <summary>
    /// The span a completion replaces. Redis keys routinely contain <c>:</c>, <c>-</c> and
    /// <c>.</c>, so the default word-splitting would replace only part of a token.
    /// </summary>
    protected override Task<TextSpan> GetSpanToReplaceByCompletionAsync(
        string text,
        int caret,
        CancellationToken cancellationToken)
    {
        CaretContext context = Caret(text, caret);
        return Task.FromResult(new TextSpan(context.Start, context.Length));
    }

    protected override Task<IReadOnlyList<CompletionItem>> GetCompletionItemsAsync(
        string text,
        int caret,
        TextSpan spanToBeReplaced,
        CancellationToken cancellationToken)
    {
        CaretContext context = Caret(text, caret);
        string prefix = context.Current?.Text ?? "";

        return Task.FromResult(context.ArgumentIndex switch
        {
            < 0 => [],
            0 => CompleteCommandNames(prefix),
            _ => CompleteArguments(context, prefix),
        });
    }

    private IReadOnlyList<CompletionItem> CompleteCommandNames(string prefix)
    {
        var items = new List<CompletionItem>();

        if (prefix.StartsWith(':'))
        {
            foreach (MetaCommand meta in MetaCommand.All)
            {
                if (meta.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    items.Add(new CompletionItem(
                        meta.Name,
                        new FormattedString(meta.Name, MetaCommandFormat),
                        meta.Name,
                        _ => Task.FromResult(new FormattedString(meta.Summary))));
                }
            }

            return items;
        }

        foreach (CommandInfo command in _context.Commands.StartingWith(prefix.ToUpperInvariant()))
        {
            items.Add(CreateCommandItem(command, command.Name));
        }

        return items;
    }

    private IReadOnlyList<CompletionItem> CompleteArguments(CaretContext context, string prefix)
    {
        CommandInfo? command = _context.Commands.Find(context.CommandName);
        if (command is null)
        {
            return [];
        }

        // `CLIENT ` completes to its subcommands.
        if (context.ArgumentIndex == 1 && command.IsContainer)
        {
            var subcommands = new List<CompletionItem>();
            foreach (CommandInfo subcommand in command.Subcommands)
            {
                string leaf = subcommand.Name[(subcommand.Name.IndexOf('|') + 1)..];
                if (leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    subcommands.Add(CreateCommandItem(subcommand, leaf));
                }
            }

            if (subcommands.Count > 0)
            {
                return subcommands;
            }
        }

        CommandInfo target = context.ResolveCommand(_context.Commands) ?? command;

        // Offer the command's keyword arguments that have not been typed yet.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = context.CommandIndex + 1; i < context.Tokens.Count; i++)
        {
            if (i != context.Index)
            {
                used.Add(context.Tokens[i].Text);
            }
        }

        var items = new List<CompletionItem>();
        foreach (string token in target.Tokens)
        {
            if (used.Contains(token) || !token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            items.Add(new CompletionItem(
                token,
                new FormattedString(token, OptionToken),
                token,
                _ => Task.FromResult(new FormattedString($"{target.DisplayName} option"))));
        }

        return items;
    }

    private CompletionItem CreateCommandItem(CommandInfo command, string replacement) =>
        new(replacement,
            new FormattedString(replacement, command.IsContainer ? Dim : ConsoleFormat.None),
            replacement,
            _ => Task.FromResult(DescribeCommand(command)));

    /// <summary>The documentation pane shown beside a selected completion.</summary>
    internal static FormattedString DescribeCommand(CommandInfo command)
    {
        var builder = new FormattedStringBuilder();
        builder.Append(new FormattedString(command.Syntax, Heading));

        if (command.Summary is { Length: > 0 })
        {
            builder.Append("\n\n");
            builder.Append(command.Summary);
        }

        if (command.DescribeFacts(" ", " · ") is { Length: > 0 } facts)
        {
            builder.Append("\n\n");
            builder.Append(new FormattedString(facts, Dim));
        }

        return builder.ToFormattedString();
    }

    /// <summary>
    /// The redis-cli inline hint equivalent: one overload whose signature is the full syntax, with
    /// the argument under the caret highlighted (DESIGN.md §8.2).
    /// </summary>
    protected override Task<(IReadOnlyList<OverloadItem>, int)> GetOverloadsAsync(
        string text,
        int caret,
        CancellationToken cancellationToken)
    {
        if (!_context.ShowHints)
        {
            return Task.FromResult<(IReadOnlyList<OverloadItem>, int)>(([], 0));
        }

        CaretContext context = Caret(text, caret);
        CommandInfo? command = context.ResolveCommand(_context.Commands);
        if (command is null)
        {
            return Task.FromResult<(IReadOnlyList<OverloadItem>, int)>(([], 0));
        }

        var parameters = new List<OverloadItem.Parameter>(command.Arguments.Count);
        foreach (CommandArgument argument in command.Arguments)
        {
            parameters.Add(new OverloadItem.Parameter(
                argument.DisplayText ?? argument.Name,
                new FormattedString(argument.ToSyntax())));
        }

        var item = new OverloadItem(
            new FormattedString(command.Syntax, Heading),
            new FormattedString(command.Summary ?? ""),
            FormattedString.Empty,
            parameters);

        // Argument 1 of the command is parameter 0 of the signature. A subcommand consumes one
        // extra token.
        int consumed = command.ParentName is null ? 1 : 2;
        int argumentIndex = Math.Clamp(context.ArgumentIndex - consumed, 0, Math.Max(0, parameters.Count - 1));

        return Task.FromResult<(IReadOnlyList<OverloadItem>, int)>(([item], argumentIndex));
    }

    protected override Task<IReadOnlyCollection<FormatSpan>> HighlightCallbackAsync(
        string text,
        CancellationToken cancellationToken)
    {
        CaretContext context = Caret(text, text.Length);
        IReadOnlyList<InputToken> tokens = context.Tokens;

        var spans = new List<FormatSpan>(tokens.Count);
        if (tokens.Count == 0)
        {
            return Task.FromResult<IReadOnlyCollection<FormatSpan>>(spans);
        }

        CommandInfo? command = context.ResolveCommand(_context.Commands);

        for (int i = 0; i < tokens.Count; i++)
        {
            InputToken token = tokens[i];
            ConsoleFormat? format = ClassifyToken(context, command, token, i);
            if (format is { } value)
            {
                spans.Add(new FormatSpan(token.Start, token.Length, value));
            }
        }

        return Task.FromResult<IReadOnlyCollection<FormatSpan>>(spans);
    }

    private ConsoleFormat? ClassifyToken(
        in CaretContext context,
        CommandInfo? command,
        InputToken token,
        int index)
    {
        if (index < context.CommandIndex)
        {
            return Number; // The repeat prefix.
        }

        if (index == context.CommandIndex)
        {
            if (token.Text.StartsWith(':'))
            {
                return MetaCommandFormat;
            }

            return _context.Commands.Find(token.Text) is null ? CommandUnknown : CommandKnown;
        }

        // A container's subcommand is part of the command name.
        if (index == context.CommandIndex + 1 && command?.ParentName is not null)
        {
            return CommandKnown;
        }

        if (token.Kind != InputTokenKind.Unquoted)
        {
            return QuotedString;
        }

        if (command is not null && IsKnownToken(command, token.Text))
        {
            return OptionToken;
        }

        return IsNumeric(token.Text) ? Number : null;
    }

    private static bool IsKnownToken(CommandInfo command, string text)
    {
        foreach (string token in command.Tokens)
        {
            if (string.Equals(token, text, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNumeric(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        return double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _);
    }

    /// <summary>
    /// Enter submits, unless the line has an unbalanced quote — then it inserts a newline, so a
    /// long value can be typed across lines. A genuine improvement over redis-cli (DESIGN.md §8.2).
    /// </summary>
    protected override Task<KeyPress> TransformKeyPressAsync(
        string text,
        int caret,
        KeyPress keyPress,
        CancellationToken cancellationToken)
    {
        ConsoleKeyInfo key = keyPress.ConsoleKeyInfo;
        if (key.Key == ConsoleKey.Enter &&
            key.Modifiers == 0 &&
            text.Length > 0 &&
            !InputParser.TryTokenize(text, out _, out _))
        {
            return Task.FromResult(new KeyPress(NewLineKey));
        }

        return Task.FromResult(keyPress);
    }

    protected override IEnumerable<(KeyPressPattern, KeyPressCallbackAsync)> GetKeyPressCallbacks()
    {
        yield return (new KeyPressPattern(ConsoleKey.F1), OpenDocumentationAsync);
        yield return (new KeyPressPattern(ConsoleModifiers.Control, ConsoleKey.D), ExitOnEmptyLineAsync);
    }

    private Task<KeyPressCallbackResult?> OpenDocumentationAsync(string text, int caret, CancellationToken cancellationToken)
    {
        CaretContext context = Caret(text, caret);
        CommandInfo? command = context.ResolveCommand(_context.Commands);
        if (command is not null)
        {
            // Valkey documents the same commands at its own domain (DESIGN.md §11).
            string slug = command.Name.Replace('|', '-').ToLowerInvariant();
            TryOpenBrowser($"{_context.DocumentationBaseUrl}/{slug}/");
        }

        return Task.FromResult<KeyPressCallbackResult?>(null);
    }

    private static Task<KeyPressCallbackResult?> ExitOnEmptyLineAsync(string text, int caret, CancellationToken cancellationToken)
        => Task.FromResult<KeyPressCallbackResult?>(text.Length == 0 ? new ExitReplResult() : null);

    private static void TryOpenBrowser(string url)
    {
        try
        {
            using Process? _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No browser available; silently ignore rather than corrupting the prompt.
        }
    }
}

/// <summary>Returned from the Ctrl+D key binding to end the session.</summary>
public sealed class ExitReplResult() : KeyPressCallbackResult("", "");

/// <summary>What the prompt callbacks need from the session, kept narrow so they are testable.</summary>
public interface IReplContext
{
    CommandTable Commands { get; }

    bool ShowHints { get; }

    /// <summary>Base URL for F1, e.g. <c>https://redis.io/commands</c>.</summary>
    string DocumentationBaseUrl { get; }
}
