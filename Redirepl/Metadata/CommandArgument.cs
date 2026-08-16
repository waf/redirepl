using System.Text;

namespace Redirepl.Metadata;

/// <summary>
/// One node of a command's argument tree, as described by <c>COMMAND DOCS</c>.
/// </summary>
/// <remarks>
/// See https://redis.io/docs/latest/develop/reference/command-arguments/. The tree is what drives
/// argument-position completion and the syntax line shown in the overload pane (DESIGN.md §8.2).
/// </remarks>
public sealed class CommandArgument
{
    public required string Name { get; init; }

    public required CommandArgumentType Type { get; init; }

    /// <summary>How the argument should be shown to the user; falls back to <see cref="Name"/>.</summary>
    public string? DisplayText { get; init; }

    /// <summary>The literal keyword that introduces this argument, e.g. <c>EX</c> for <c>EX seconds</c>.</summary>
    public string? Token { get; init; }

    public bool Optional { get; init; }

    public bool Multiple { get; init; }

    /// <summary>When repeated, the token repeats with each value rather than appearing once.</summary>
    public bool MultipleToken { get; init; }

    public string? Since { get; init; }

    /// <summary>Children of a <c>oneof</c> (alternatives) or <c>block</c> (sequence).</summary>
    public IReadOnlyList<CommandArgument> Arguments { get; init; } = [];

    /// <summary>Every literal keyword this argument could contribute, used for token completion.</summary>
    public IEnumerable<string> EnumerateTokens()
    {
        if (Token is not null)
        {
            yield return Token;
        }

        foreach (CommandArgument child in Arguments)
        {
            foreach (string token in child.EnumerateTokens())
            {
                yield return token;
            }
        }
    }

    /// <summary>Renders this node the way redis.io documents it, e.g. <c>[EX seconds]</c>.</summary>
    public string ToSyntax()
    {
        var text = new StringBuilder();
        AppendSyntax(text);
        return text.ToString();
    }

    /// <summary>True when this node contributes nothing but a keyword.</summary>
    public bool IsToken => Type == CommandArgumentType.PureToken;

    /// <param name="asAlternative">
    /// True when this node is one branch of a choice. Alternatives already sit inside their
    /// parent's brackets, so they must not add their own <c>[ ]</c> — but a nested choice still
    /// needs its <c>&lt; &gt;</c>.
    /// </param>
    internal void AppendSyntax(StringBuilder text, bool asAlternative = false)
    {
        bool optional = Optional && !asAlternative;

        // redis.io's convention: [x] is optional, <a|b> is a required choice. Brackets already
        // delimit an optional choice, so angle brackets are only added when it is required.
        StringBuilder core = Render(includeToken: true, allowAngles: !optional);

        if (optional)
        {
            text.Append('[');
        }

        text.Append(core);

        if (Multiple)
        {
            // `key [key ...]`, or `TOKEN value [TOKEN value ...]` when the token repeats too.
            text.Append(" [")
                .Append(Render(includeToken: MultipleToken, allowAngles: !optional))
                .Append(" ...]");
        }

        if (optional)
        {
            text.Append(']');
        }
    }

    private StringBuilder Render(bool includeToken, bool allowAngles)
    {
        var core = new StringBuilder();
        AppendCore(core, includeToken, allowAngles);
        if (core.Length == 0)
        {
            core.Append(DisplayText ?? Name);
        }

        return core;
    }

    private void AppendCore(StringBuilder text, bool includeToken, bool allowAngles)
    {
        if (Type == CommandArgumentType.PureToken)
        {
            // MIGRATE's key selector is `<key | "">`, an alternative whose token is the empty
            // string; rendering it as nothing would leave a dangling `key|`.
            string token = Token ?? DisplayText ?? Name;
            text.Append(token.Length == 0 ? "\"\"" : token);
            return;
        }

        // A block or a choice can itself be introduced by a keyword — BITFIELD's `GET encoding
        // offset` is a block whose token is GET — so the token is emitted for every type.
        if (includeToken && Token is { Length: > 0 })
        {
            text.Append(Token).Append(' ');
        }

        switch (Type)
        {
            case CommandArgumentType.OneOf:
            {
                bool angled = allowAngles && Arguments.Count > 1;
                if (angled)
                {
                    text.Append('<');
                }

                for (int i = 0; i < Arguments.Count; i++)
                {
                    if (i > 0)
                    {
                        text.Append('|');
                    }

                    Arguments[i].AppendSyntax(text, asAlternative: true);
                }

                if (angled)
                {
                    text.Append('>');
                }

                return;
            }

            case CommandArgumentType.Block:
                for (int i = 0; i < Arguments.Count; i++)
                {
                    if (i > 0)
                    {
                        text.Append(' ');
                    }

                    Arguments[i].AppendSyntax(text);
                }

                return;

            default:
                text.Append(DisplayText ?? Name);
                return;
        }
    }

}

public enum CommandArgumentType
{
    Unknown,
    String,
    Integer,
    Double,
    Key,
    Pattern,
    UnixTime,

    /// <summary>A bare keyword such as <c>NX</c>, contributing no value of its own.</summary>
    PureToken,

    /// <summary>A choice between its children.</summary>
    OneOf,

    /// <summary>A sequence of its children.</summary>
    Block,
}
