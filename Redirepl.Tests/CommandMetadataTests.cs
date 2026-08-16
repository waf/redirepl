using System.Diagnostics;
using Redirepl.Metadata;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Command metadata built from the live <c>COMMAND DOCS</c> reply (DESIGN.md D3, §8.2).
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class CommandMetadataTests(RedisFixture redis) : IAsyncLifetime
{
    private CommandTable _table = CommandTable.Empty;

    public async Task InitializeAsync()
    {
        if (RedisAvailability.SkipReason is not null)
        {
            return;
        }

        IReadOnlyList<CommandInfo>? commands = await CommandDocs.LoadAsync(redis.Connection, CancellationToken.None);
        Assert.NotNull(commands);
        _table = CommandTable.Create(commands!);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [RedisFact]
    public void Loads_the_whole_command_set()
    {
        // Redis 8 ships ~240 top-level commands; the exact number varies with modules.
        Assert.True(_table.Count > 150, $"Only {_table.Count} commands were loaded.");
        Assert.NotNull(_table.Find("GET"));
        Assert.NotNull(_table.Find("SET"));
        Assert.NotNull(_table.Find("SUBSCRIBE"));
    }

    [RedisFact]
    public void Carries_the_documentation_fields()
    {
        CommandInfo get = _table.Find("GET")!;

        Assert.Equal("GET", get.Name);
        Assert.Equal("string", get.Group);
        Assert.Equal("1.0.0", get.Since);
        Assert.Equal("O(1)", get.Complexity);
        Assert.Contains("Returns the string value", get.Summary);
    }

    [RedisFact]
    public void Lookup_is_case_insensitive()
    {
        Assert.NotNull(_table.Find("get"));
        Assert.NotNull(_table.Find("GeT"));
    }

    [RedisTheory]
    [InlineData("GET", "GET key")]
    [InlineData("APPEND", "APPEND key value")]
    [InlineData("LPUSH", "LPUSH key element [element ...]")]
    [InlineData("EXPIRE", "EXPIRE key seconds [NX|XX|GT|LT]")]
    [InlineData("SETRANGE", "SETRANGE key offset value")]
    public void Renders_the_documented_syntax(string name, string expected)
    {
        Assert.Equal(expected, _table.Find(name)!.Syntax);
    }

    [RedisFact]
    public void Renders_a_command_with_nested_optional_groups()
    {
        string syntax = _table.Find("SET")!.Syntax;

        // Exact text moves as Redis adds options (8.4 added IFEQ/IFNE), so assert the structure.
        Assert.StartsWith("SET key value ", syntax);
        Assert.Contains("[GET]", syntax);
        Assert.Contains("NX|XX", syntax);
        Assert.Contains("EX seconds", syntax);
        Assert.Contains("KEEPTTL", syntax);
    }

    [RedisFact]
    public void A_block_or_choice_keeps_the_keyword_that_introduces_it()
    {
        // Regression: only leaf arguments emitted their token, so `SORT ... [LIMIT offset count]`
        // rendered as `[offset count]` and BITFIELD lost its GET/SET/INCRBY keywords entirely.
        Assert.Contains("[LIMIT offset count]", _table.Find("SORT")!.Syntax);
        Assert.Contains("GET encoding offset", _table.Find("BITFIELD")!.Syntax);
        Assert.Contains("FIELDS numfields", _table.Find("HEXPIRE")!.Syntax);
    }

    [RedisFact]
    public void An_alternative_whose_token_is_the_empty_string_renders_as_quotes()
    {
        // MIGRATE's key selector is `<key | "">`; rendering the empty token as nothing used to
        // leave a dangling `key| `.
        Assert.Contains("<key|\"\">", _table.Find("MIGRATE")!.Syntax);
    }

    [RedisFact]
    public void Required_choices_are_angle_bracketed_and_nest()
    {
        // Without this, `BYRADIUS radius M|KM|FT|MI|BYBOX ...` reads as one flat alternation.
        Assert.Contains("<BYRADIUS radius <M|KM|FT|MI>|BYBOX", _table.Find("GEOSEARCH")!.Syntax);
        Assert.Contains("<LEFT|RIGHT>", _table.Find("LMPOP")!.Syntax);
        Assert.Contains("TYPE <NORMAL|", _table.Find("CLIENT|KILL")!.Syntax);
    }

    [RedisFact]
    public void Optional_choices_use_brackets_only_never_both()
    {
        string expire = _table.Find("EXPIRE")!.Syntax;

        Assert.Contains("[NX|XX|GT|LT]", expire);
        Assert.DoesNotContain("[<", expire);
    }

    [RedisFact]
    public void Parses_the_argument_tree()
    {
        CommandInfo set = _table.Find("SET")!;

        Assert.Equal("key", set.Arguments[0].Name);
        Assert.Equal(CommandArgumentType.Key, set.Arguments[0].Type);
        Assert.Equal(CommandArgumentType.String, set.Arguments[1].Type);

        CommandArgument condition = set.Arguments[2];
        Assert.Equal(CommandArgumentType.OneOf, condition.Type);
        Assert.True(condition.Optional);
        Assert.Contains(condition.Arguments, a => a is { Type: CommandArgumentType.PureToken, Token: "NX" });
    }

    [RedisFact]
    public void Parses_multiple_and_multiple_token_flags()
    {
        CommandArgument element = _table.Find("LPUSH")!.Arguments[1];

        Assert.True(element.Multiple);
        Assert.False(element.Optional);
    }

    [RedisFact]
    public void Container_commands_expose_their_subcommands()
    {
        CommandInfo client = _table.Find("CLIENT")!;

        Assert.True(client.IsContainer);
        Assert.Contains(client.Subcommands, s => s.Name == "CLIENT|LIST");

        CommandInfo list = _table.Find("CLIENT|LIST")!;
        Assert.Equal("CLIENT LIST", list.DisplayName);
        Assert.Equal("CLIENT", list.ParentName);
        Assert.StartsWith("CLIENT LIST", list.Syntax);
    }

    [RedisFact]
    public void Subcommands_resolve_from_two_tokens()
    {
        Assert.Equal("CLIENT|LIST", _table.Find("CLIENT", "LIST")!.Name);

        // An unknown subcommand falls back to the container so hints still show something useful.
        Assert.Equal("CLIENT", _table.Find("CLIENT", "NOPE")!.Name);
        Assert.Equal("CLIENT", _table.Find("CLIENT", null)!.Name);
    }

    [RedisFact]
    public void Prefix_search_returns_a_sorted_slice()
    {
        ReadOnlySpan<CommandInfo> matches = _table.StartingWith("GETR");

        Assert.False(matches.IsEmpty);
        foreach (CommandInfo match in matches)
        {
            Assert.StartsWith("GETR", match.Name, StringComparison.Ordinal);
        }

        Assert.Equal(_table.Count, _table.StartingWith("").Length);
        Assert.True(_table.StartingWith("ZZZZNOPE").IsEmpty);
    }

    [RedisFact]
    public void Prefix_search_is_fast_enough_for_a_keystroke()
    {
        // DESIGN.md §10 budgets 10 ms per keystroke for completion over the whole table.
        string[] prefixes = ["", "S", "SE", "GET", "CLIENT", "X", "ZZ"];

        // Warm up so JIT is not charged to the measurement.
        foreach (string prefix in prefixes)
        {
            _ = _table.StartingWith(prefix).Length;
        }

        var stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++)
        {
            foreach (string prefix in prefixes)
            {
                _ = _table.StartingWith(prefix).Length;
            }
        }

        stopwatch.Stop();
        double perLookup = stopwatch.Elapsed.TotalMilliseconds / (1000 * prefixes.Length);
        Assert.True(perLookup < 1.0, $"Prefix search took {perLookup:F4} ms per lookup.");
    }
}
