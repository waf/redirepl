using System.Text;
using Redic.Cli;
using Redic.Rendering;
using Redic.Repl;
using Redic.Tests.Infrastructure;

namespace Redic.Tests;

/// <summary>
/// End-to-end smoke tests of the real prompt loop: scripted keystrokes go through PrettyPrompt,
/// the callbacks and the session, and the rendered replies are asserted.
/// </summary>
/// <remarks>
/// This covers the wiring that <see cref="ReplSessionTests"/> deliberately bypasses — the
/// <see cref="ReplSession.RunAsync"/> loop, key bindings and PromptResult handling.
/// </remarks>
[Collection(RedisCollection.Name)]
public sealed class ReplLoopTests
{
    private static RedicOptions Options() => new()
    {
        Host = RedisAvailability.Host,
        Port = RedisAvailability.Port,
        Database = RedisAvailability.Database,
        ConnectTimeout = 5,
    };

    private static async Task<(string Rendered, int ExitCode)> RunAsync(FakeConsole console)
    {
        var buffer = new MemoryStream();
        var sink = new OutputSink(buffer);
        await using var session = new ReplSession(Options(), sink, colors: false);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int exitCode = await session.RunAsync(timeout.Token, console, historyFilePath: null);

        sink.Flush();
        return (StripBanner(Encoding.UTF8.GetString(buffer.ToArray())), exitCode);
    }

    /// <summary>Drops the "Connected to …" line so assertions can focus on rendered replies.</summary>
    private static string StripBanner(string output)
    {
        if (!output.StartsWith("Connected to", StringComparison.Ordinal))
        {
            return output;
        }

        int newline = output.IndexOf('\n');
        return newline < 0 ? "" : output[(newline + 1)..];
    }

    [RedisFact]
    public async Task Typing_a_command_and_pressing_enter_runs_it()
    {
        var console = new FakeConsole().SubmitLine("PING").PressCtrlD();

        (string rendered, int exitCode) = await RunAsync(console);

        Assert.Equal(ExitCodes.Ok, exitCode);
        Assert.Contains("PONG", rendered);
    }

    [RedisFact]
    public async Task Several_commands_run_in_sequence()
    {
        string key = $"t:{Guid.NewGuid():N}";
        var console = new FakeConsole()
            .SubmitLine($"SET {key} hello")
            .SubmitLine($"GET {key}")
            .SubmitLine($"DEL {key}")
            .PressCtrlD();

        (string rendered, _) = await RunAsync(console);

        Assert.Equal("OK\n\"hello\"\n(integer) 1\n", rendered);
    }

    [RedisFact]
    public async Task Enter_commits_the_selected_completion_then_submits()
    {
        // Typing a prefix leaves the completion list open. The first Enter commits "PING", the
        // second runs it — if Enter did not commit, "PIN" would be submitted as an unknown command.
        var console = new FakeConsole().Type("PIN").PressEnter().PressEnter().PressCtrlD();

        (string rendered, _) = await RunAsync(console);

        Assert.Equal("PONG\n", rendered);
    }

    [RedisFact]
    public async Task Enter_submits_directly_when_no_completion_list_is_open()
    {
        // GET takes no keyword arguments, so the list is closed at the end of the line and a
        // single Enter runs the command.
        var console = new FakeConsole()
            .Type($"GET t:{Guid.NewGuid():N}")
            .PressEnter()
            .PressCtrlD();

        (string rendered, _) = await RunAsync(console);

        Assert.Equal("(nil)\n", rendered);
    }

    [RedisFact]
    public async Task Ctrl_d_on_an_empty_line_exits()
    {
        (_, int exitCode) = await RunAsync(new FakeConsole().PressCtrlD());

        Assert.Equal(ExitCodes.Ok, exitCode);
    }

    [RedisFact]
    public async Task Quit_exits_the_loop()
    {
        // No Ctrl+D queued: if QUIT did not end the loop, ReadKey would throw.
        (_, int exitCode) = await RunAsync(new FakeConsole().SubmitLine("QUIT"));

        Assert.Equal(ExitCodes.Ok, exitCode);
    }

    [RedisFact]
    public async Task A_repeat_prefix_works_through_the_prompt()
    {
        var console = new FakeConsole().SubmitLine("3 PING").PressCtrlD();

        (string rendered, _) = await RunAsync(console);

        Assert.Equal("PONG\nPONG\nPONG\n", rendered);
    }

    [RedisFact]
    public async Task Client_side_help_runs_without_touching_the_server()
    {
        var console = new FakeConsole().SubmitLine("HELP GET").PressCtrlD();

        (string rendered, _) = await RunAsync(console);

        Assert.Contains("GET key", rendered);
    }

    [RedisFact]
    public async Task An_unbalanced_quote_keeps_the_line_open_until_it_is_closed()
    {
        // Enter after `SET k "a` inserts a newline instead of submitting; the command only runs
        // once the quote is closed.
        string key = $"t:{Guid.NewGuid():N}";
        var console = new FakeConsole()
            .Type($"SET {key} \"a")
            .PressEnter()
            .SubmitLine("b\"")
            .SubmitLine($"DEL {key}")
            .PressCtrlD();

        (string rendered, _) = await RunAsync(console);

        Assert.StartsWith("OK\n", rendered);
        Assert.EndsWith("(integer) 1\n", rendered);
    }
}
