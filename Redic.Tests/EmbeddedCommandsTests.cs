using Redic.Metadata;
using Redic.Tests.Infrastructure;

namespace Redic.Tests;

/// <summary>
/// The compiled-in fallback command table (DESIGN.md D3).
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class EmbeddedCommandsTests(RedisFixture redis)
{
    /// <summary>
    /// Regenerates <c>Redic/Metadata/commands.json</c> from the connected server. Normally skipped:
    /// run it deliberately after a server upgrade, then commit the result.
    /// </summary>
    /// <remarks>
    /// Enable by setting <c>REDIC_REGENERATE_COMMANDS=1</c>.
    /// </remarks>
    [RedisFact]
    public async Task RegenerateEmbeddedCommands()
    {
        if (Environment.GetEnvironmentVariable("REDIC_REGENERATE_COMMANDS") != "1")
        {
            return;
        }

        IReadOnlyList<CommandInfo>? commands = await CommandDocs.LoadAsync(redis.Connection, CancellationToken.None);
        Assert.NotNull(commands);

        string json = EmbeddedCommands.Serialize(commands!);
        string path = Path.Combine(FindRepositoryRoot(), "Redic", "Metadata", "commands.json");
        await File.WriteAllTextAsync(path, json);
    }

    [Fact]
    public void The_embedded_table_loads_and_covers_the_core_command_set()
    {
        CommandTable table = EmbeddedCommands.Commands;

        Assert.True(table.Count > 150, $"The embedded snapshot only has {table.Count} commands.");
        Assert.NotNull(table.Find("GET"));
        Assert.NotNull(table.Find("SET"));
        Assert.NotNull(table.Find("SUBSCRIBE"));
    }

    [Fact]
    public void The_embedded_table_round_trips_argument_structure()
    {
        CommandTable table = EmbeddedCommands.Commands;

        Assert.Equal("GET key", table.Find("GET")!.Syntax);
        Assert.Equal("LPUSH key element [element ...]", table.Find("LPUSH")!.Syntax);
        Assert.Equal("EXPIRE key seconds [NX|XX|GT|LT]", table.Find("EXPIRE")!.Syntax);
        Assert.Contains("[LIMIT offset count]", table.Find("SORT")!.Syntax);
        Assert.Contains("<key|\"\">", table.Find("MIGRATE")!.Syntax);
    }

    [Fact]
    public void The_embedded_table_keeps_documentation_and_subcommands()
    {
        CommandInfo get = EmbeddedCommands.Commands.Find("GET")!;
        Assert.Equal("string", get.Group);
        Assert.Equal("1.0.0", get.Since);
        Assert.Contains("Returns the string value", get.Summary);

        CommandInfo client = EmbeddedCommands.Commands.Find("CLIENT")!;
        Assert.True(client.IsContainer);
        Assert.Equal("CLIENT LIST", EmbeddedCommands.Commands.Find("CLIENT|LIST")!.DisplayName);
    }

    [RedisFact]
    public async Task The_embedded_table_agrees_with_the_live_server_on_stable_commands()
    {
        IReadOnlyList<CommandInfo>? commands = await CommandDocs.LoadAsync(redis.Connection, CancellationToken.None);
        CommandTable live = CommandTable.Create(commands!);
        CommandTable embedded = EmbeddedCommands.Commands;

        // These have been stable for years; a mismatch means the snapshot needs regenerating.
        foreach (string name in new[] { "GET", "APPEND", "LPUSH", "EXPIRE", "SETRANGE", "TTL" })
        {
            Assert.Equal(live.Find(name)!.Syntax, embedded.Find(name)!.Syntax);
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DESIGN.md")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
