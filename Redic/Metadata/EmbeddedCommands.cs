using System.Reflection;
using System.Text.Json;

namespace Redic.Metadata;

/// <summary>
/// The command table compiled into the binary, used when the server cannot answer
/// <c>COMMAND DOCS</c> and to give the prompt useful completions before it has connected
/// (DESIGN.md D3).
/// </summary>
/// <remarks>
/// The snapshot is generated from a reference server and checked in; regenerate it with the
/// <c>RegenerateEmbeddedCommands</c> test. Because it only ever matters for servers too old for
/// <c>COMMAND DOCS</c> — and hints are advisory, since unknown commands are still sent verbatim —
/// a slightly stale snapshot is harmless.
/// </remarks>
public static class EmbeddedCommands
{
    internal const string ResourceName = "Redic.Metadata.commands.json";

    private static readonly Lazy<CommandTable> Table = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The embedded table, or <see cref="CommandTable.Empty"/> if it cannot be read.</summary>
    public static CommandTable Commands => Table.Value;

    private static CommandTable Load()
    {
        try
        {
            using Stream? stream = typeof(EmbeddedCommands).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                return CommandTable.Empty;
            }

            Dictionary<string, CommandSnapshot>? snapshot = JsonSerializer.Deserialize(
                stream,
                CommandSnapshotContext.Default.DictionaryStringCommandSnapshot);

            return snapshot is null ? CommandTable.Empty : CommandTable.Create(Convert(snapshot));
        }
        catch (Exception ex) when (ex is JsonException or IOException or BadImageFormatException)
        {
            // The fallback is advisory; never let it break startup.
            return CommandTable.Empty;
        }
    }

    internal static IEnumerable<CommandInfo> Convert(Dictionary<string, CommandSnapshot> snapshot)
    {
        foreach ((string name, CommandSnapshot command) in snapshot)
        {
            yield return ToCommandInfo(name, command);
        }
    }

    private static CommandInfo ToCommandInfo(string name, CommandSnapshot snapshot) => new()
    {
        Name = name.ToUpperInvariant(),
        Summary = snapshot.Summary,
        Since = snapshot.Since,
        Group = snapshot.Group,
        Complexity = snapshot.Complexity,
        Arguments = ToArguments(snapshot.Arguments),
        Subcommands = snapshot.Subcommands is null
            ? []
            : [.. snapshot.Subcommands.Select(s => ToCommandInfo(s.Key, s.Value))],
    };

    private static IReadOnlyList<CommandArgument> ToArguments(List<ArgumentSnapshot>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return [];
        }

        var converted = new List<CommandArgument>(arguments.Count);
        foreach (ArgumentSnapshot argument in arguments)
        {
            converted.Add(new CommandArgument
            {
                Name = argument.Name ?? "",
                Type = ParseType(argument.Type),
                DisplayText = argument.Display ?? argument.Name,
                Token = argument.Token,
                Optional = argument.Optional,
                Multiple = argument.Multiple,
                MultipleToken = argument.MultipleToken,
                Arguments = ToArguments(argument.Arguments),
            });
        }

        return converted;
    }

    private static CommandArgumentType ParseType(string? type) =>
        Enum.TryParse(type, ignoreCase: true, out CommandArgumentType parsed)
            ? parsed
            : CommandArgumentType.Unknown;

    /// <summary>Serialises a live table back to the snapshot format, for the regeneration tool.</summary>
    internal static string Serialize(IEnumerable<CommandInfo> commands)
    {
        var snapshot = new Dictionary<string, CommandSnapshot>(StringComparer.Ordinal);
        foreach (CommandInfo command in commands.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            snapshot[command.Name] = ToSnapshot(command);
        }

        return JsonSerializer.Serialize(snapshot, CommandSnapshotContext.Default.DictionaryStringCommandSnapshot);
    }

    private static CommandSnapshot ToSnapshot(CommandInfo command) => new()
    {
        Summary = command.Summary,
        Since = command.Since,
        Group = command.Group,
        Complexity = command.Complexity,
        Arguments = ToSnapshot(command.Arguments),
        Subcommands = command.Subcommands.Count == 0
            ? null
            : command.Subcommands
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .ToDictionary(s => s.Name, ToSnapshot, StringComparer.Ordinal),
    };

    private static List<ArgumentSnapshot>? ToSnapshot(IReadOnlyList<CommandArgument> arguments)
    {
        if (arguments.Count == 0)
        {
            return null;
        }

        var snapshot = new List<ArgumentSnapshot>(arguments.Count);
        foreach (CommandArgument argument in arguments)
        {
            snapshot.Add(new ArgumentSnapshot
            {
                Name = argument.Name,
                Type = argument.Type.ToString(),
                Display = argument.DisplayText == argument.Name ? null : argument.DisplayText,
                Token = argument.Token,
                Optional = argument.Optional,
                Multiple = argument.Multiple,
                MultipleToken = argument.MultipleToken,
                Arguments = ToSnapshot(argument.Arguments),
            });
        }

        return snapshot;
    }
}
