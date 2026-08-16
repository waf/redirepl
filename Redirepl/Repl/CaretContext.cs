using Redirepl.Metadata;

namespace Redirepl.Repl;

/// <summary>
/// Where the caret sits within a partially typed line: which token it is in, what should be
/// replaced by a completion, and which command the line names.
/// </summary>
/// <remarks>
/// Shared by completion, the overload pane and highlighting so all three agree on token positions
/// — including when a repeat prefix such as <c>5 GET k</c> shifts everything right by one.
/// </remarks>
internal readonly struct CaretContext
{
    private CaretContext(
        IReadOnlyList<InputToken> tokens,
        int index,
        int start,
        int length,
        int commandIndex)
    {
        Tokens = tokens;
        Index = index;
        Start = start;
        Length = length;
        CommandIndex = commandIndex;
    }

    public IReadOnlyList<InputToken> Tokens { get; }

    /// <summary>Index of the token the caret is in, or <see cref="IReadOnlyCollection{T}.Count"/> when starting a new one.</summary>
    public int Index { get; }

    /// <summary>Start of the span a completion should replace.</summary>
    public int Start { get; }

    /// <summary>Length of that span; zero when the caret is starting a fresh token.</summary>
    public int Length { get; }

    /// <summary>Index of the command name, which is 1 when a repeat count precedes it.</summary>
    public int CommandIndex { get; }

    /// <summary>Position of the caret's token relative to the command name; 0 is the command.</summary>
    public int ArgumentIndex => Index - CommandIndex;

    /// <summary>The token being typed, or empty when starting a new one.</summary>
    public InputToken? Current => Index < Tokens.Count ? Tokens[Index] : null;

    public string CommandName =>
        CommandIndex < Tokens.Count ? Tokens[CommandIndex].Text.ToUpperInvariant() : "";

    public string? SubcommandName =>
        CommandIndex + 1 < Tokens.Count ? Tokens[CommandIndex + 1].Text.ToUpperInvariant() : null;

    public static CaretContext Create(string text, int caret) =>
        Create(InputParser.TokenizeForEditing(text), caret);

    /// <summary>
    /// Locates the caret in a line that has already been tokenized.
    /// </summary>
    /// <remarks>
    /// PrettyPrompt fires four callbacks for a single key press and they need the same context, so
    /// the tokens are passed in rather than recomputed — see
    /// <see cref="RedireplPromptCallbacks"/>, which memoizes them for the line being typed.
    /// </remarks>
    public static CaretContext Create(IReadOnlyList<InputToken> tokens, int caret)
    {
        int index = tokens.Count;
        int start = caret;
        int length = 0;

        for (int i = 0; i < tokens.Count; i++)
        {
            InputToken token = tokens[i];
            if (caret >= token.Start && caret <= token.End)
            {
                index = i;
                start = token.Start;
                length = token.Length;
                break;
            }

            if (caret < token.Start)
            {
                // The caret is in whitespace before this token, so it is starting a new one here.
                index = i;
                break;
            }
        }

        return new CaretContext(tokens, index, start, length, FindCommandIndex(tokens, caret));
    }

    /// <summary>
    /// A leading integer is a repeat count, so the command sits one token later — but only once
    /// something follows it, matching <see cref="InputParser"/>.
    /// </summary>
    private static int FindCommandIndex(IReadOnlyList<InputToken> tokens, int caret)
    {
        if (tokens.Count == 0 || !IsInteger(tokens[0]))
        {
            return 0;
        }

        bool somethingFollows = tokens.Count > 1 || caret > tokens[0].End;
        return somethingFollows ? 1 : 0;
    }

    private static bool IsInteger(InputToken token)
    {
        if (token.Value.Length == 0)
        {
            return false;
        }

        foreach (byte b in token.Value)
        {
            if (b is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Resolves the command the line names, following a container into its subcommand.</summary>
    public CommandInfo? ResolveCommand(CommandTable table)
    {
        if (CommandName.Length == 0)
        {
            return null;
        }

        CommandInfo? command = table.Find(CommandName);
        if (command is null)
        {
            return null;
        }

        // Only treat the next token as a subcommand once it is complete, so the container's own
        // hint stays visible while it is being typed.
        if (command.IsContainer && SubcommandName is { Length: > 0 } && Index > CommandIndex + 1)
        {
            return table.Find(CommandName, SubcommandName) ?? command;
        }

        return command;
    }
}
