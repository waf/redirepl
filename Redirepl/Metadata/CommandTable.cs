namespace Redirepl.Metadata;

/// <summary>
/// Lookup structure over the command metadata, shaped for the completion hot path
/// (DESIGN.md §10: precomputed sorted arrays, no LINQ per keystroke).
/// </summary>
public sealed class CommandTable
{
    private readonly CommandInfo[] _topLevel;
    private readonly string[] _topLevelNames;
    private readonly Dictionary<string, CommandInfo> _byName;

    private CommandTable(CommandInfo[] topLevel, Dictionary<string, CommandInfo> byName)
    {
        _topLevel = topLevel;
        _byName = byName;
        _topLevelNames = new string[topLevel.Length];
        for (int i = 0; i < topLevel.Length; i++)
        {
            _topLevelNames[i] = topLevel[i].Name;
        }
    }

    public static CommandTable Empty { get; } = new([], []);

    /// <summary>Top-level commands, sorted by name.</summary>
    public IReadOnlyList<CommandInfo> Commands => _topLevel;

    public int Count => _topLevel.Length;

    public static CommandTable Create(IEnumerable<CommandInfo> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);

        CommandInfo[] topLevel = [.. commands];
        Array.Sort(topLevel, static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        var byName = new Dictionary<string, CommandInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (CommandInfo command in topLevel)
        {
            byName[command.Name] = command;
            foreach (CommandInfo subcommand in command.Subcommands)
            {
                byName[subcommand.Name] = subcommand;
            }
        }

        return new CommandTable(topLevel, byName);
    }

    /// <summary>Finds a command by canonical name, e.g. <c>SET</c> or <c>CLIENT|LIST</c>.</summary>
    public CommandInfo? Find(string name) =>
        name.Length > 0 && _byName.TryGetValue(name, out CommandInfo? command) ? command : null;

    /// <summary>Finds a subcommand, falling back to the container when there is no such subcommand.</summary>
    public CommandInfo? Find(string container, string? subcommand)
    {
        if (subcommand is { Length: > 0 } && Find($"{container}|{subcommand}") is { } found)
        {
            return found;
        }

        return Find(container);
    }

    /// <summary>
    /// Top-level commands whose name starts with <paramref name="prefix"/>, as a slice of the
    /// pre-sorted array. An empty prefix returns everything.
    /// </summary>
    public ReadOnlySpan<CommandInfo> StartingWith(string prefix)
    {
        if (prefix.Length == 0)
        {
            return _topLevel;
        }

        int start = LowerBound(prefix);
        int end = start;
        while (end < _topLevelNames.Length &&
               _topLevelNames[end].StartsWith(prefix, StringComparison.Ordinal))
        {
            end++;
        }

        return _topLevel.AsSpan(start, end - start);
    }

    /// <summary>Index of the first name that is not ordered before <paramref name="prefix"/>.</summary>
    private int LowerBound(string prefix)
    {
        int low = 0;
        int high = _topLevelNames.Length;
        while (low < high)
        {
            int mid = (int)(((uint)low + (uint)high) >> 1);
            if (string.CompareOrdinal(_topLevelNames[mid], prefix) < 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }
}
