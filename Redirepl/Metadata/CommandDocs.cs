using Redirepl.Protocol;

namespace Redirepl.Metadata;

/// <summary>
/// Turns a <c>COMMAND DOCS</c> reply into <see cref="CommandInfo"/> objects (DESIGN.md D3).
/// </summary>
/// <remarks>
/// Driving completion from the live reply is what makes module commands, Valkey extras and any
/// future command autocomplete without a redirepl release. The reply is a map of command name to a map
/// of properties, with subcommands nested under a <c>subcommands</c> map keyed <c>client|list</c>.
/// </remarks>
public static class CommandDocs
{
    /// <summary>Issues <c>COMMAND DOCS</c> and parses the reply.</summary>
    /// <returns>Null when the server does not support the command.</returns>
    public static async Task<IReadOnlyList<CommandInfo>?> LoadAsync(
        RespConnection connection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        RespValue reply = await connection
            .ExecuteToValueAsync([CommandArg.Text("COMMAND"), CommandArg.Text("DOCS")], cancellationToken)
            .ConfigureAwait(false);

        return reply.IsError ? null : Parse(reply);
    }

    public static IReadOnlyList<CommandInfo> Parse(RespValue reply)
    {
        ArgumentNullException.ThrowIfNull(reply);

        var commands = new List<CommandInfo>();
        if (reply.Items is null)
        {
            return commands;
        }

        // The reply is a map, so items alternate name, properties. Older servers answer COMMAND
        // DOCS with a flat array of the same pairs, which this handles identically.
        for (int i = 0; i + 1 < reply.Items.Length; i += 2)
        {
            CommandInfo? command = ParseCommand(reply.Items[i].Text, reply.Items[i + 1]);
            if (command is not null)
            {
                commands.Add(command);
            }
        }

        return commands;
    }

    private static CommandInfo? ParseCommand(string name, RespValue properties)
    {
        if (properties.Items is null)
        {
            return null;
        }

        return new CommandInfo
        {
            Name = name.ToUpperInvariant(),
            Summary = properties["summary"]?.Text,
            Since = properties["since"]?.Text,
            Group = properties["group"]?.Text,
            Complexity = properties["complexity"]?.Text,
            Arguments = ParseArguments(properties["arguments"]),
            Subcommands = ParseSubcommands(properties["subcommands"]),
        };
    }

    private static IReadOnlyList<CommandInfo> ParseSubcommands(RespValue? subcommands)
    {
        if (subcommands?.Items is null)
        {
            return [];
        }

        var parsed = new List<CommandInfo>();
        for (int i = 0; i + 1 < subcommands.Items.Length; i += 2)
        {
            CommandInfo? subcommand = ParseCommand(subcommands.Items[i].Text, subcommands.Items[i + 1]);
            if (subcommand is not null)
            {
                parsed.Add(subcommand);
            }
        }

        return parsed;
    }

    private static IReadOnlyList<CommandArgument> ParseArguments(RespValue? arguments)
    {
        if (arguments?.Items is null || arguments.Items.Length == 0)
        {
            return [];
        }

        var parsed = new List<CommandArgument>(arguments.Items.Length);
        foreach (RespValue item in arguments.Items)
        {
            CommandArgument? argument = ParseArgument(item);
            if (argument is not null)
            {
                parsed.Add(argument);
            }
        }

        return parsed;
    }

    private static CommandArgument? ParseArgument(RespValue node)
    {
        if (node.Items is null)
        {
            return null;
        }

        bool optional = false;
        bool multiple = false;
        bool multipleToken = false;

        if (node["flags"]?.Items is { } flags)
        {
            foreach (RespValue flag in flags)
            {
                switch (flag.Text)
                {
                    case "optional":
                        optional = true;
                        break;
                    case "multiple":
                        multiple = true;
                        break;
                    case "multiple_token":
                        multipleToken = true;
                        break;
                }
            }
        }

        string name = node["name"]?.Text ?? "";
        return new CommandArgument
        {
            Name = name,
            Type = ParseType(node["type"]?.Text),
            DisplayText = node["display_text"]?.Text ?? (name.Length > 0 ? name : null),
            Token = node["token"]?.Text,
            Optional = optional,
            Multiple = multiple,
            MultipleToken = multipleToken,
            Since = node["since"]?.Text,
            Arguments = ParseArguments(node["arguments"]),
        };
    }

    private static CommandArgumentType ParseType(string? type) => type switch
    {
        "string" => CommandArgumentType.String,
        "integer" => CommandArgumentType.Integer,
        "double" => CommandArgumentType.Double,
        "key" => CommandArgumentType.Key,
        "pattern" => CommandArgumentType.Pattern,
        "unix-time" => CommandArgumentType.UnixTime,
        "pure-token" => CommandArgumentType.PureToken,
        "oneof" => CommandArgumentType.OneOf,
        "block" => CommandArgumentType.Block,
        _ => CommandArgumentType.Unknown,
    };
}
