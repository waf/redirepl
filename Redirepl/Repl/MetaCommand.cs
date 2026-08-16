namespace Redirepl.Repl;

/// <summary>
/// A redirepl-specific REPL command. These are <c>:</c>-prefixed so they can never collide with a
/// server command, present or future (DESIGN.md §8.1).
/// </summary>
public sealed record MetaCommand(string Name, string Usage, string Summary)
{
    public static IReadOnlyList<MetaCommand> All { get; } =
    [
        new(":help", ":help", "Show redirepl's own help."),
        new(":set", ":set hints on|off", "Change a session setting."),
        new(":decode", ":decode <chain|off>", "Decode reply values for the rest of the session."),
    ];

    public static MetaCommand? Find(string name)
    {
        foreach (MetaCommand meta in All)
        {
            if (string.Equals(meta.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return meta;
            }
        }

        return null;
    }
}
