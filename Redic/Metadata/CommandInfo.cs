using System.Text;

namespace Redic.Metadata;

/// <summary>
/// Everything redic knows about one server command (DESIGN.md §3, §8.2).
/// </summary>
public sealed class CommandInfo
{
    private string? _syntax;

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

    /// <summary>The name as a user types it, with the pipe replaced by a space.</summary>
    public string DisplayName => Name.Replace('|', ' ');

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
