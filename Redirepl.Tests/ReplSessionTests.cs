using System.Text;
using Redirepl.Cli;
using Redirepl.Rendering;
using Redirepl.Repl;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Drives <see cref="ReplSession.ExecuteLineAsync"/> directly, so the whole command-dispatch path —
/// client-side commands, meta-commands, repeat counts and prompt state — is covered without a
/// terminal (DESIGN.md §8.1, §12).
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class ReplSessionTests
{
    private static RedireplOptions Options() => new()
    {
        Connection =
        {
            Host = RedisAvailability.Host,
            Port = RedisAvailability.Port,
            Database = RedisAvailability.Database,
            ConnectTimeout = 5,
        },
    };

    private static async Task<(string Output, bool Continue, ReplSession Session)> RunAsync(params string[] lines)
    {
        var buffer = new MemoryStream();
        var sink = new OutputSink(buffer);
        var session = new ReplSession(Options(), sink, colors: false);

        bool keepGoing = true;
        foreach (string line in lines)
        {
            keepGoing = await session.ExecuteLineAsync(line, CancellationToken.None);
        }

        sink.Flush();
        return (Encoding.UTF8.GetString(buffer.ToArray()), keepGoing, session);
    }

    [RedisFact]
    public async Task Runs_a_server_command_and_renders_the_reply()
    {
        (string output, bool keepGoing, ReplSession session) = await RunAsync("PING");
        await session.DisposeAsync();

        Assert.Equal("PONG\n", output);
        Assert.True(keepGoing);
    }

    [RedisFact]
    public async Task A_repeat_prefix_runs_the_command_repeatedly()
    {
        (string output, _, ReplSession session) = await RunAsync("3 PING");
        await session.DisposeAsync();

        Assert.Equal("PONG\nPONG\nPONG\n", output);
    }

    [RedisFact]
    public async Task Quoting_rules_apply_to_typed_input()
    {
        string key = $"t:{Guid.NewGuid():N}";
        (string output, _, ReplSession session) = await RunAsync(
            $"SET {key} \"a b\\x41\"",
            $"GET {key}",
            $"DEL {key}");
        await session.DisposeAsync();

        Assert.Equal("OK\n\"a bA\"\n(integer) 1\n", output);
    }

    [RedisFact]
    public async Task Malformed_quoting_is_reported_without_contacting_the_server()
    {
        (string output, _, ReplSession session) = await RunAsync("SET k \"oops");
        await session.DisposeAsync();

        Assert.Equal("Invalid argument(s)\n", output);
    }

    [RedisFact]
    public async Task Blank_lines_do_nothing()
    {
        (string output, _, ReplSession session) = await RunAsync("", "   ");
        await session.DisposeAsync();

        Assert.Equal("", output);
    }

    [Theory]
    [InlineData("QUIT")]
    [InlineData("EXIT")]
    [InlineData("quit")]
    public async Task Quit_and_exit_end_the_session(string line)
    {
        (_, bool keepGoing, ReplSession session) = await RunAsync(line);
        await session.DisposeAsync();

        Assert.False(keepGoing);
    }

    [RedisFact]
    public async Task Select_updates_the_database_shown_in_the_prompt()
    {
        (_, _, ReplSession session) = await RunAsync("SELECT 3");
        try
        {
            Assert.Equal(3, session.Database);
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [RedisFact]
    public async Task Multi_and_discard_toggle_the_transaction_state()
    {
        var buffer = new MemoryStream();
        var sink = new OutputSink(buffer);
        await using var session = new ReplSession(Options(), sink, colors: false);

        Assert.False(session.InTransaction);

        await session.ExecuteLineAsync("MULTI", CancellationToken.None);
        Assert.True(session.InTransaction);

        await session.ExecuteLineAsync("DISCARD", CancellationToken.None);
        Assert.False(session.InTransaction);
    }

    [RedisFact]
    public async Task A_failed_command_does_not_change_tracked_state()
    {
        var buffer = new MemoryStream();
        var sink = new OutputSink(buffer);
        await using var session = new ReplSession(Options(), sink, colors: false);

        await session.ExecuteLineAsync("SELECT notanumber", CancellationToken.None);

        Assert.Equal(RedisAvailability.Database, session.Database);
    }

    [RedisFact]
    public async Task Help_for_a_command_shows_its_syntax_and_facts()
    {
        (string output, _, ReplSession session) = await RunAsync("HELP GET");
        await session.DisposeAsync();

        Assert.Contains("GET key", output);
        Assert.Contains("since: 1.0.0", output);
        Assert.Contains("group: string", output);
    }

    [RedisFact]
    public async Task Help_resolves_a_subcommand()
    {
        (string output, _, ReplSession session) = await RunAsync("HELP CLIENT SETNAME");
        await session.DisposeAsync();

        Assert.Contains("CLIENT SETNAME", output);
    }

    [RedisFact]
    public async Task Help_for_a_container_lists_its_subcommands()
    {
        (string output, _, ReplSession session) = await RunAsync("HELP CLIENT");
        await session.DisposeAsync();

        Assert.Contains("Subcommands:", output);
        Assert.Contains("CLIENT LIST", output);
    }

    [RedisFact]
    public async Task Help_for_a_group_lists_its_commands()
    {
        (string output, _, ReplSession session) = await RunAsync("HELP @string");
        await session.DisposeAsync();

        Assert.Contains("GETRANGE", output);
        Assert.Contains("APPEND", output);
    }

    [RedisFact]
    public async Task Help_for_an_unknown_group_lists_the_known_ones()
    {
        (string output, _, ReplSession session) = await RunAsync("HELP @nosuchgroup");
        await session.DisposeAsync();

        Assert.Contains("Unknown group", output);
        Assert.Contains("string", output);
    }

    [RedisFact]
    public async Task Help_for_an_unknown_command_says_so()
    {
        (string output, _, ReplSession session) = await RunAsync("HELP NOSUCHCOMMAND");
        await session.DisposeAsync();

        Assert.Contains("Unknown command", output);
    }

    [RedisFact]
    public async Task Bare_help_describes_redirepl_itself()
    {
        (string output, _, ReplSession session) = await RunAsync("HELP");
        await session.DisposeAsync();

        Assert.Contains("redirepl", output);
        Assert.Contains("QUIT / EXIT", output);
        Assert.Contains(":set", output);
    }

    [Fact]
    public async Task Meta_command_set_hints_toggles_the_overload_pane()
    {
        var sink = new OutputSink(new MemoryStream());
        await using var session = new ReplSession(Options(), sink, colors: false);

        Assert.True(session.ShowHints);

        await session.ExecuteLineAsync(":set hints off", CancellationToken.None);
        Assert.False(session.ShowHints);

        await session.ExecuteLineAsync(":set hints on", CancellationToken.None);
        Assert.True(session.ShowHints);
    }

    [Fact]
    public async Task Meta_command_set_rejects_bad_arguments()
    {
        (string output, _, ReplSession session) = await RunAsync(":set hints maybe");
        await session.DisposeAsync();

        Assert.Contains("Usage: :set hints on|off", output);
    }

    [Fact]
    public async Task An_unknown_meta_command_is_reported()
    {
        (string output, _, ReplSession session) = await RunAsync(":nope");
        await session.DisposeAsync();

        Assert.Contains("Unknown redirepl command", output);
    }

    [Fact]
    public async Task Connect_validates_its_arguments()
    {
        (string output, _, ReplSession session) = await RunAsync("CONNECT");
        await session.DisposeAsync();

        Assert.Contains("Usage: CONNECT", output);
    }

    [Fact]
    public async Task A_failed_connection_is_reported_and_leaves_the_session_usable()
    {
        var buffer = new MemoryStream();
        var sink = new OutputSink(buffer);
        RedireplOptions options = Options();
        options.Connection.Port = 1;
        options.Connection.ConnectTimeout = 2;

        await using var session = new ReplSession(options, sink, colors: false);
        bool keepGoing = await session.ExecuteLineAsync("PING", CancellationToken.None);

        sink.Flush();
        Assert.True(keepGoing);
        Assert.False(session.IsConnected);
        Assert.Contains("Could not connect", Encoding.UTF8.GetString(buffer.ToArray()));
    }

    [Fact]
    public void The_history_file_honours_its_environment_variable()
    {
        string? original = Environment.GetEnvironmentVariable("REDIREPL_HISTFILE");
        try
        {
            Environment.SetEnvironmentVariable("REDIREPL_HISTFILE", @"X:\somewhere\hist");
            Assert.Equal(@"X:\somewhere\hist", ReplSession.HistoryFilePath);

            Environment.SetEnvironmentVariable("REDIREPL_HISTFILE", null);
            Assert.EndsWith(".redirepl_history", ReplSession.HistoryFilePath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REDIREPL_HISTFILE", original);
        }
    }
}
