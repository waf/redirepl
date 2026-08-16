using System.Text;

namespace Redirepl.Metadata;

/// <summary>
/// Everything redirepl knows about one server command (DESIGN.md §3, §8.2).
/// </summary>
public sealed class CommandInfo
{
    private string? _syntax;
    private string? _displayName;
    private IReadOnlyList<string>? _tokens;

    /// <summary>
    /// Canonical upper-case name. Subcommands keep the wire form with a pipe, e.g. <c>CLIENT|LIST</c>.
    /// </summary>
    public required string Name { get; init; }

    public string? Summary { get; init; }

    public string? Since { get; init; }

    public string? Group { get; init; }

    public string? Complexity { get; init; }

    public IReadOnlyList<CommandArgument> Arguments { get; init; } = [];

    public IReadOnlyList<CommandInfo> Subcommands { get; init; } = [];

    /// <summary>True for containers such as <c>CLIENT</c> that only exist to hold subcommands.</summary>
    public bool IsContainer => Subcommands.Count > 0;

    /// <summary>
    /// The name as a user types it, with the pipe replaced by a space. Cached, because completion
    /// reads it once per candidate token while building the pane.
    /// </summary>
    public string DisplayName => _displayName ??= Name.Replace('|', ' ');

    /// <summary>For a subcommand, the container's name; otherwise null.</summary>
    public string? ParentName
    {
        get
        {
            int pipe = Name.IndexOf('|');
            return pipe < 0 ? null : Name[..pipe];
        }
    }

    /// <summary>
    /// The full syntax line, e.g.
    /// <c>SET key value [NX|XX] [GET] [EX seconds|PX milliseconds|KEEPTTL]</c>.
    /// </summary>
    public string Syntax => _syntax ??= BuildSyntax();

    /// <summary>
    /// Every literal keyword this command accepts (<c>NX</c>, <c>EX</c>, <c>WITHSCORES</c>, …),
    /// deduplicated — the candidates for argument-position completion (DESIGN.md §8.2).
    /// </summary>
    public IReadOnlyList<string> Tokens => _tokens ??= BuildTokens();

    /// <summary>
    /// The since/group/complexity line, skipping whatever the server did not supply and returning
    /// empty when it supplied none of them.
    /// </summary>
    /// <param name="label">Between a label and its value: <c>": "</c> in HELP, <c>" "</c> in the pane.</param>
    /// <param name="separator">Between facts.</param>
    public string DescribeFacts(string label, string separator)
    {
        var facts = new List<string>(3);
        foreach ((string name, string? value) in
                 (ReadOnlySpan<(string, string?)>)[("since", Since), ("group", Group), ("complexity", Complexity)])
        {
            if (value is { Length: > 0 })
            {
                facts.Add($"{name}{label}{value}");
            }
        }

        return string.Join(separator, facts);
    }

    private IReadOnlyList<string> BuildTokens()
    {
        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CommandArgument argument in Arguments)
        {
            foreach (string token in argument.EnumerateTokens())
            {
                if (token.Length > 0 && seen.Add(token))
                {
                    tokens.Add(token);
                }
            }
        }

        tokens.Sort(StringComparer.Ordinal);
        return tokens;
    }

    private string BuildSyntax()
    {
        var text = new StringBuilder(DisplayName);
        foreach (CommandArgument argument in Arguments)
        {
            text.Append(' ');
            argument.AppendSyntax(text);
        }

        return text.ToString();
    }
}
