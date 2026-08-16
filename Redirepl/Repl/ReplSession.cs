using PrettyPrompt;
using PrettyPrompt.Consoles;
using PrettyPrompt.Highlighting;
using Redirepl.Cli;
using Redirepl.Codecs;
using Redirepl.Metadata;
using Redirepl.Modes;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Repl;

/// <summary>
/// The interactive session: prompt loop, connection state, client-side commands and reply
/// rendering (DESIGN.md §8).
/// </summary>
public sealed class ReplSession : IReplContext, IAsyncDisposable
{
    private static readonly ConsoleFormat PromptFormat = new(AnsiColor.BrightCyan);
    private static readonly ConsoleFormat StateFormat = new(AnsiColor.BrightBlack);

    // Spelled out as bytes rather than written into a string literal: a raw ESC has ended up in
    // a source file where the escape was meant, after which git treats the file as binary and it
    // never shows a readable diff again (CLAUDE.md).
    private static ReadOnlySpan<byte> DimOn => [0x1b, (byte)'[', (byte)'2', (byte)'m'];

    private static ReadOnlySpan<byte> DimOff => [0x1b, (byte)'[', (byte)'0', (byte)'m'];

    private readonly RedireplOptions _options;
    private readonly OutputSink _sink;
    private readonly IRespVisitor _renderer;
    private readonly OutputFormat _format;
    private readonly ConnectionOptions _connectionOptions;
    private readonly bool _colors;

    private RespConnection? _connection;

    /// <summary>Session-wide decode chain set with <c>:decode</c>; null means values are shown as-is.</summary>
    private CodecChain? _decode;

    /// <param name="format">
    /// How replies are rendered. Only <see cref="OutputFormat.Tty"/> is reachable from the
    /// interactive prompt; batch mode passes whatever the command line resolved to.
    /// </param>
    public ReplSession(RedireplOptions options, OutputSink sink, bool colors, OutputFormat format = OutputFormat.Tty)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sink);

        _options = options;
        _sink = sink;
        _format = format;
        _colors = colors;
        _renderer = ReplyRenderer.Create(
            format, sink, colors, options.MultiBulkDelimiter, options.CommandDelimiter);
        _connectionOptions = options.Connection;
        Database = _connectionOptions.Database;
    }

    /// <summary>
    /// Starts from the compiled-in snapshot so completion and HELP work before — or without — a
    /// connection, and is replaced by the live <c>COMMAND DOCS</c> table once connected
    /// (DESIGN.md D3).
    /// </summary>
    public CommandTable Commands { get; private set; } = EmbeddedCommands.Commands;

    public bool ShowHints { get; private set; } = true;

    public string DocumentationBaseUrl { get; private set; } = "https://redis.io/commands";

    public int Database { get; private set; }

    /// <summary>True between MULTI and EXEC/DISCARD, so the prompt can show <c>(TX)</c>.</summary>
    public bool InTransaction { get; private set; }

    public bool IsConnected => _connection is not null;

    public static string HistoryFilePath =>
        Environment.GetEnvironmentVariable("REDIREPL_HISTFILE") ??
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".redirepl_history");

    /// <param name="console">
    /// Overrides the terminal PrettyPrompt drives. Only tests pass this, so the prompt loop can be
    /// exercised with scripted keystrokes.
    /// </param>
    /// <param name="historyFilePath">Overrides the persistent history location; null disables it.</param>
    public async Task<int> RunAsync(
        CancellationToken cancellationToken,
        IConsole? console = null,
        string? historyFilePath = null)
    {
        WriteStartupHint();
        await TryConnectAsync(announce: true, cancellationToken).ConfigureAwait(false);

        // PrettyPrompt's default key bindings: Enter commits the selected completion when the
        // completion list is open, and submits otherwise; Shift+Enter and Alt+Enter insert a
        // newline. TransformKeyPressAsync relies on that newline binding.
        //
        // The overload pane is the exception: it has no default trigger and never opens on its
        // own, so binding one is what makes the hints visible at all. Space is the moment they are
        // wanted — the completion list closes there, because PrettyPrompt closes it whenever the
        // span a completion would replace moves to a different token (DESIGN.md §8.2).
        var configuration = new PromptConfiguration(
            keyBindings: new KeyBindings(
                triggerOverloadList: new[] { new KeyPressPattern(ConsoleKey.Spacebar) }),
            prompt: BuildPrompt());
        await using var prompt = new Prompt(
            historyFilePath ?? (console is null ? HistoryFilePath : null),
            new RedireplPromptCallbacks(this),
            console,
            configuration);

        while (!cancellationToken.IsCancellationRequested)
        {
            // Anything the server pushed while the last command was being typed is printed now,
            // rather than appearing later in front of an unrelated reply (DESIGN.md §8.3).
            await FlushPendingPushesAsync(cancellationToken).ConfigureAwait(false);
            configuration.Prompt = BuildPrompt();

            PromptResult result = await prompt.ReadLineAsync().ConfigureAwait(false);
            if (result is ExitReplResult)
            {
                return ExitCodes.Ok;
            }

            if (!result.IsSuccess)
            {
                // Ctrl+C at the prompt clears the line rather than exiting.
                continue;
            }

            if (!await ExecuteLineAsync(result.Text, result.CancellationToken).ConfigureAwait(false))
            {
                return ExitCodes.Ok;
            }
        }

        return ExitCodes.Ok;
    }

    /// <summary>Runs one line of input.</summary>
    /// <returns>False when the session should end.</returns>
    public async Task<bool> ExecuteLineAsync(string line, CancellationToken cancellationToken)
    {
        ParsedCommand parsed = InputParser.Parse(line);

        if (parsed.IsError)
        {
            WriteLine(parsed.Error!);
            return true;
        }

        if (parsed.IsEmpty)
        {
            return true;
        }

        string name = parsed.CommandName;

        if (name.StartsWith(':'))
        {
            RunMetaCommand(parsed);
            return true;
        }

        switch (name)
        {
            case "QUIT":
            case "EXIT":
                return false;

            case "CLEAR":
                TryClearScreen();
                return true;

            case "HELP":
                WriteHelp(parsed);
                return true;

            case "CONNECT":
                await ReconnectFromCommandAsync(parsed, cancellationToken).ConfigureAwait(false);
                return true;
        }

        await RunServerCommandAsync(parsed, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task RunServerCommandAsync(ParsedCommand parsed, CancellationToken cancellationToken)
    {
        if (!await TryConnectAsync(announce: false, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var args = new List<CommandArg>(parsed.Arguments.Count);
        foreach (InputToken token in parsed.Arguments)
        {
            args.Add(new CommandArg(token.Value));
        }

        OutputSink? fileSink = null;
        try
        {
            IRespVisitor renderer = _renderer;

            if (parsed.OutputFile is { } path)
            {
                // Same contract as -o: exact value bytes, no reply terminator.
                fileSink = new OutputSink(File.Create(path), ownsStream: true);
                renderer = new RawRenderer(fileSink, "\n"u8.ToArray(), []);
            }

            // A per-command `| chain` overrides the session default set with :decode.
            CodecChain? chain = parsed.Decode ?? _decode;
            if (chain is not null)
            {
                renderer = new DecodingVisitor(renderer, chain, Console.Error);
            }

            if (StreamingMode.IsStreaming(parsed.CommandName))
            {
                await RunStreamingCommandAsync(parsed.CommandName, args, renderer, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            for (long i = 0; i < parsed.Repeat; i++)
            {
                RespType type = _options.Cluster
                    ? await ExecuteFollowingRedirectsAsync(args, renderer, cancellationToken).ConfigureAwait(false)
                    : await _connection!.ExecuteAsync(args, renderer, cancellationToken).ConfigureAwait(false);

                _sink.Flush();
                TrackStateChange(parsed, type);
            }

            if (parsed.OutputFile is { } written)
            {
                fileSink!.Dispose();
                fileSink = null;
                WriteLine($"(wrote {new FileInfo(written).Length:N0} bytes to {written})");
            }
        }
        catch (OperationCanceledException)
        {
            // A half-read reply cannot be resumed, so drop the connection and reconnect lazily —
            // the same thing redis-cli does for an interrupted blocking command (DESIGN.md §8.1).
            WriteLine("(command interrupted)");
            await DropConnectionAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RespProtocolException or RedireplConnectionException or IOException)
        {
            WriteLine($"Error: {ex.Message}");
            await DropConnectionAsync().ConfigureAwait(false);
        }
        finally
        {
            fileSink?.Dispose();
        }
    }

    /// <summary>
    /// Runs a command under <c>-c</c>, following <c>MOVED</c>/<c>ASK</c> redirects and moving the
    /// session — prompt included — to whichever node answered (DESIGN.md §6).
    /// </summary>
    private async Task<RespType> ExecuteFollowingRedirectsAsync(
        IReadOnlyList<CommandArg> args,
        IRespVisitor renderer,
        CancellationToken cancellationToken)
    {
        ClusterResult result = await ClusterRedirect.ExecuteAsync(
            _connection!,
            args,
            _ => renderer,
            async (host, port) =>
            {
                // Updating the options is what moves the prompt to the new node, the way
                // redis-cli refreshes its own after a redirect.
                _connectionOptions.Host = host;
                _connectionOptions.Port = port;
                _connectionOptions.UnixSocket = null;
                _connectionOptions.Database = Database;

                RespConnection moved = await RespConnection
                    .ConnectAsync(_connectionOptions, cancellationToken)
                    .ConfigureAwait(false);

                if (_options.ShowPushes ?? _format == OutputFormat.Tty)
                {
                    moved.PushVisitor = new PushPrefixVisitor(_renderer, _sink);
                }

                return moved;
            },
            redirect => WriteLine(ClusterRedirect.Describe(redirect)),
            cancellationToken).ConfigureAwait(false);

        _connection = result.Connection;
        return result.Type;
    }

    /// <summary>
    /// Prints any push frames that arrived while the prompt was idle. Public so batch mode and
    /// tests can drive it without going through <see cref="RunAsync"/>.
    /// </summary>
    public async Task FlushPendingPushesAsync(CancellationToken cancellationToken)
    {
        if (_connection is null)
        {
            return;
        }

        try
        {
            await _connection.DrainPushesAsync(cancellationToken).ConfigureAwait(false);
            _sink.Flush();
        }
        catch (Exception ex) when (ex is RespProtocolException or RedireplConnectionException or IOException)
        {
            await DropConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs SUBSCRIBE or MONITOR: leave the prompt, print frames as they arrive, Ctrl+C to come
    /// back (DESIGN.md §8.3).
    /// </summary>
    private async Task RunStreamingCommandAsync(
        string commandName,
        IReadOnlyList<CommandArg> args,
        IRespVisitor renderer,
        CancellationToken cancellationToken)
    {
        // redis-cli prints this for pub/sub only, and only when the output is formatted. It leaves
        // MONITOR to speak for itself, since its first line is the OK that confirms the mode.
        if (_format == OutputFormat.Tty && StreamingMode.IsSubscribe(commandName))
        {
            WriteLine("Reading messages... (press Ctrl-C to quit)");
        }

        try
        {
            await StreamingMode
                .RunAsync(_connection!, args, renderer, _sink, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C can land in the middle of a frame, and a half-read one cannot be resumed, so
            // the connection goes rather than being unsubscribed; the next command reconnects.
            _sink.Flush();
            await DropConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Mirrors the server-side state the prompt displays.</summary>
    private void TrackStateChange(ParsedCommand parsed, RespType replyType)
    {
        if (replyType.IsError())
        {
            return;
        }

        switch (parsed.CommandName)
        {
            case "SELECT":
                if (parsed.Arguments.Count > 1 && int.TryParse(parsed.Arguments[1].Text, out int database))
                {
                    Database = database;
                }

                break;

            case "MULTI":
                InTransaction = true;
                break;

            case "EXEC":
            case "DISCARD":
            case "RESET":
                InTransaction = false;
                break;
        }
    }

    private void RunMetaCommand(ParsedCommand parsed)
    {
        IReadOnlyList<InputToken> args = parsed.Arguments;
        switch (parsed.CommandName)
        {
            case ":HELP":
                WriteRedireplHelp();
                return;

            case ":SET":
                if (args.Count == 3 &&
                    string.Equals(args[1].Text, "hints", StringComparison.OrdinalIgnoreCase) &&
                    TryParseOnOff(args[2].Text, out bool on))
                {
                    ShowHints = on;
                    WriteLine($"hints {(on ? "on" : "off")}");
                    return;
                }

                WriteLine("Usage: :set hints on|off");
                return;

            case ":DECODE":
                if (args.Count != 2)
                {
                    WriteLine($"Usage: :decode <chain|off>   (current: {_decode?.Spec ?? "off"})");
                    return;
                }

                if (string.Equals(args[1].Text, "off", StringComparison.OrdinalIgnoreCase))
                {
                    _decode = null;
                    WriteLine("decode off");
                    return;
                }

                if (!CodecChain.TryParse(args[1].Text, out CodecChain chain, out string chainError))
                {
                    WriteLine(chainError);
                    return;
                }

                _decode = chain;
                WriteLine($"decode {chain.Spec}");
                return;

            default:
                WriteLine($"Unknown redirepl command '{parsed.Arguments[0].Text}'. Try :help.");
                return;
        }
    }

    private static bool TryParseOnOff(string text, out bool value)
    {
        string normalized = text.ToLowerInvariant();
        value = normalized is "on" or "yes" or "true";
        return value || normalized is "off" or "no" or "false";
    }

    private async Task ReconnectFromCommandAsync(ParsedCommand parsed, CancellationToken cancellationToken)
    {
        IReadOnlyList<InputToken> args = parsed.Arguments;
        if (args.Count is < 2 or > 3)
        {
            WriteLine("Usage: CONNECT <host> [port]");
            return;
        }

        _connectionOptions.Host = args[1].Text;
        _connectionOptions.UnixSocket = null;
        if (args.Count == 3)
        {
            if (!int.TryParse(args[2].Text, out int port))
            {
                WriteLine($"Invalid port '{args[2].Text}'.");
                return;
            }

            _connectionOptions.Port = port;
        }

        await DropConnectionAsync().ConfigureAwait(false);
        await TryConnectAsync(announce: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryConnectAsync(bool announce, CancellationToken cancellationToken)
    {
        if (_connection is not null)
        {
            return true;
        }

        try
        {
            _connectionOptions.Database = Database;
            _connection = await RespConnection.ConnectAsync(_connectionOptions, cancellationToken).ConfigureAwait(false);
            InTransaction = false;

            // Out-of-band pushes (client-side-caching invalidations, and messages for channels
            // subscribed to earlier in the session) are marked and printed. The default follows
            // --show-pushes: on at the prompt, off in a script, where a push would corrupt output
            // meant to be parsed.
            if (_options.ShowPushes ?? _format == OutputFormat.Tty)
            {
                _connection.PushVisitor = new PushPrefixVisitor(_renderer, _sink);
            }

            if (_connection.ServerName.Contains("valkey", StringComparison.OrdinalIgnoreCase))
            {
                DocumentationBaseUrl = "https://valkey.io/commands";
            }

            await LoadCommandTableAsync(cancellationToken).ConfigureAwait(false);

            if (announce)
            {
                WriteLine($"Connected to {_connectionOptions.Describe()} ({_connection.DescribeServer()}).");
            }

            return true;
        }
        catch (Exception ex) when (ex is RedireplConnectionException or RespProtocolException)
        {
            WriteLine($"Could not connect to {_connectionOptions.Describe()}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Builds the completion model from the connected server, so module and version-specific
    /// commands are covered (DESIGN.md D3).
    /// </summary>
    private async Task LoadCommandTableAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<CommandInfo>? commands = await CommandDocs
                .LoadAsync(_connection!, cancellationToken)
                .ConfigureAwait(false);

            if (commands is { Count: > 0 })
            {
                Commands = CommandTable.Create(commands);
            }
        }
        catch (Exception ex) when (ex is RespProtocolException or RedireplConnectionException)
        {
            // Completion is advisory, so a server without COMMAND DOCS keeps the embedded table
            // rather than losing hints entirely.
        }
    }

    private async Task DropConnectionAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }

        InTransaction = false;
    }

    private FormattedString BuildPrompt()
    {
        if (!IsConnected)
        {
            return new FormattedString("not connected> ", StateFormat);
        }

        var builder = new FormattedStringBuilder();
        builder.Append(new FormattedString(_connectionOptions.Describe(), PromptFormat));

        if (Database != 0)
        {
            builder.Append(new FormattedString($"[{Database}]", StateFormat));
        }

        if (InTransaction)
        {
            builder.Append(new FormattedString("(TX)", StateFormat));
        }

        builder.Append("> ");
        return builder.ToFormattedString();
    }

    private void WriteHelp(ParsedCommand parsed)
    {
        IReadOnlyList<InputToken> args = parsed.Arguments;

        if (args.Count == 1)
        {
            WriteRedireplHelp();
            return;
        }

        string topic = args[1].Text;
        if (topic.StartsWith('@'))
        {
            WriteGroupHelp(topic[1..]);
            return;
        }

        string name = topic.ToUpperInvariant();
        string? subcommand = args.Count > 2 ? args[2].Text.ToUpperInvariant() : null;
        CommandInfo? command = Commands.Find(name, subcommand);

        if (command is null)
        {
            WriteLine($"Unknown command '{topic}'. Try HELP @group, or :help.");
            return;
        }

        WriteLine("");
        WriteLine($"  {command.Syntax}");
        if (command.Summary is { Length: > 0 })
        {
            WriteLine($"  {command.Summary}");
        }

        if (command.DescribeFacts(": ", "  ") is { Length: > 0 } facts)
        {
            WriteLine($"  {facts}");
        }

        if (command.IsContainer)
        {
            WriteLine("");
            WriteLine("  Subcommands:");
            foreach (CommandInfo subcommandInfo in command.Subcommands)
            {
                WriteLine($"    {subcommandInfo.DisplayName}");
            }
        }

        WriteLine("");
    }

    private void WriteGroupHelp(string group)
    {
        var names = new List<string>();
        foreach (CommandInfo command in Commands.Commands)
        {
            if (string.Equals(command.Group, group, StringComparison.OrdinalIgnoreCase))
            {
                names.Add(command.DisplayName);
            }
        }

        if (names.Count == 0)
        {
            var groups = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CommandInfo command in Commands.Commands)
            {
                if (command.Group is { Length: > 0 })
                {
                    groups.Add(command.Group);
                }
            }

            WriteLine($"Unknown group '{group}'. Known groups: {string.Join(", ", groups)}");
            return;
        }

        WriteLine("");
        WriteLine($"  {string.Join(", ", names)}");
        WriteLine("");
    }

    /// <summary>
    /// The codec suffixes and the <c>:</c> commands are redirepl's own, so nothing in a redis-cli
    /// habit leads anyone to try them, and the completion list only offers <c>:</c> commands to
    /// someone who already typed a colon. This prints once, above the connection banner, and is
    /// the only place they are advertised without being asked for.
    /// </summary>
    private void WriteStartupHint()
    {
        // Dimmed as one block rather than per line: this is chrome above the first prompt, and it
        // should not compete with the replies underneath it.
        if (_colors)
        {
            _sink.Write(DimOn);
        }

        WriteLine("");
        WriteLine("  Type a Redis command, or :help. Suffix a command to decode its reply:");
        WriteLine("");
        WriteLine("    GET k | gzip,json      decode this reply");
        WriteLine("    GET k | zstd > file    decode it, and write it to a file");
        WriteLine("    :decode auto           decode every reply from now on");
        WriteLine("");

        // Listed from the registry, so a codec added later cannot be missing from the one place a
        // user is told which names exist.
        WriteLine(
            $"  Codecs: {string.Join(' ', CodecRegistry.TransformNames)}" +
            $", then {string.Join(' ', CodecRegistry.FormatterNames)}");
        WriteLine("");

        if (_colors)
        {
            _sink.Write(DimOff);
            _sink.Flush();
        }
    }

    private void WriteRedireplHelp()
    {
        WriteLine("");
        WriteLine("  redirepl — type a Redis command, or:");
        WriteLine("");
        WriteLine("    HELP <command>      show a command's syntax and summary");
        WriteLine("    HELP @<group>       list the commands in a group");
        WriteLine("    CONNECT <host> [p]  reconnect to another server");
        WriteLine("    CLEAR               clear the screen");
        WriteLine("    QUIT / EXIT         leave redirepl (or Ctrl+D on an empty line)");
        WriteLine("");
        foreach (MetaCommand meta in MetaCommand.All)
        {
            WriteLine($"    {meta.Usage,-19} {meta.Summary}");
        }

        WriteLine("");
        WriteLine("    GET k | gzip,json   decode this reply through a codec chain");
        WriteLine("    GET k | zstd > f    decode it, and write it to a file");
        WriteLine(
            $"    codecs: {string.Join(' ', CodecRegistry.TransformNames)}" +
            $", then {string.Join(' ', CodecRegistry.FormatterNames)}");
        WriteLine("");
        WriteLine("    5 INCR x            a leading count repeats the command");
        WriteLine("    F1                  open the current command's documentation");
        WriteLine("    Shift+Enter         insert a newline; an unbalanced quote does this too");
        WriteLine("");
    }

    private static void TryClearScreen()
    {
        try
        {
            Console.Clear();
        }
        catch (IOException)
        {
            // Not a real terminal; nothing to clear.
        }
    }

    private void WriteLine(string text)
    {
        _sink.WriteText(text);
        _sink.WriteByte((byte)'\n');
        _sink.Flush();
    }

    public async ValueTask DisposeAsync() => await DropConnectionAsync().ConfigureAwait(false);
}
