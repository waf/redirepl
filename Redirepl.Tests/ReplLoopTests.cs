using System.Text;
using System.Text.RegularExpressions;
using Redirepl.Cli;
using Redirepl.Codecs;
using Redirepl.Rendering;
using Redirepl.Repl;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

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

    /// <summary>
    /// Drops the startup hint and the "Connected to …" line so assertions can focus on rendered
    /// replies. Everything up to and including that line is banner, not output.
    /// </summary>
    private static string StripBanner(string output)
    {
        int connected = output.IndexOf("Connected to", StringComparison.Ordinal);
        if (connected < 0)
        {
            return output;
        }

        int newline = output.IndexOf('\n', connected);
        return newline < 0 ? "" : output[(newline + 1)..];
    }

    /// <summary>
    /// Drops the ANSI escapes PrettyPrompt writes between characters that are adjacent on screen —
    /// it emits one escape per format run, so a highlighted word splits the text around it.
    /// </summary>
    private static string StripAnsi(string output) =>
        Regex.Replace(output, "\u001b\\[[0-9;]*[A-Za-z]", "");

    /// <summary>
    /// Runs the loop and returns everything written, banner included.
    /// </summary>
    private static async Task<string> RunUnstrippedAsync(FakeConsole console)
    {
        var buffer = new MemoryStream();
        var sink = new OutputSink(buffer);
        await using var session = new ReplSession(Options(), sink, colors: false);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.RunAsync(timeout.Token, console, historyFilePath: null);

        sink.Flush();
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    [RedisFact]
    public async Task The_startup_hint_shows_the_codec_syntax_above_the_connection_banner()
    {
        string output = await RunUnstrippedAsync(new FakeConsole().PressCtrlD());

        // The codec suffixes and the : commands have no redis-cli equivalent, so the startup hint
        // is the only thing that offers them to someone who does not already know they exist.
        Assert.Contains("GET k | gzip,json", output);
        Assert.Contains(":decode auto", output);
        Assert.Contains(":help", output);
        Assert.True(
            output.IndexOf("GET k | gzip,json", StringComparison.Ordinal) <
            output.IndexOf("Connected to", StringComparison.Ordinal),
            "The hint belongs above the connection banner, not after it.");
    }

    [RedisFact]
    public async Task The_startup_hint_lists_every_registered_codec()
    {
        // Hardcoding the list would let a newly added codec go unmentioned in the one place a user
        // is told which names a chain may use.
        string output = await RunUnstrippedAsync(new FakeConsole().PressCtrlD());
        string hint = output[..output.IndexOf("Connected to", StringComparison.Ordinal)];

        foreach (string name in CodecRegistry.TransformNames.Concat(CodecRegistry.FormatterNames))
        {
            Assert.Contains(name, hint, StringComparison.Ordinal);
        }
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
    public async Task The_overload_pane_opens_on_the_space_that_starts_an_argument()
    {
        // Escape takes the completion pane and its copy of the syntax off the screen first, so
        // that what follows can only have been drawn by the overload pane — which opens on the
        // space, and only because Space is bound to TriggerOverloadList (PrettyPrompt gives that
        // binding no default). Rendering is incremental, so the syntax has to be absent from the
        // screen as well as from the captured output for the assertion to mean anything.
        var console = new FakeConsole()
            .Type("GET")
            .Press(new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, shift: false, alt: false, control: false))
            .ClearOutput()
            .Type($" t:{Guid.NewGuid():N}")
            .PressEnter()
            .PressCtrlD();

        (string rendered, _) = await RunAsync(console);

        Assert.Equal("(nil)\n", rendered);
        Assert.Contains("GET key", StripAnsi(console.Output));
    }

    [RedisFact]
    public async Task An_open_overload_pane_takes_the_arrow_keys_until_Escape_closes_it()
    {
        // The cost of opening the pane on space: PrettyPrompt gives it the arrow keys while it is
        // open, so Up stops reaching history mid-line. Escape gives them back.
        var up = new ConsoleKeyInfo('\0', ConsoleKey.UpArrow, shift: false, alt: false, control: false);
        var escape = new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, shift: false, alt: false, control: false);
        var console = new FakeConsole()
            .SubmitLine("PING")
            .SubmitLine("ECHO hi")
            .Type("GET ")
            .Press(up)
            .Press(escape)
            .Press(up)
            .PressEnter()
            .PressEnter()
            .PressCtrlD();

        (string rendered, _) = await RunAsync(console);

        // Only the Up after Escape recalls, so the line that runs is the one before last. Had both
        // reached history, the last reply would be PONG.
        Assert.Equal("PONG\n\"hi\"\n\"hi\"\n", rendered);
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
