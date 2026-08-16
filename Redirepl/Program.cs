using System.CommandLine;
using System.CommandLine.Parsing;
using Redirepl.Cli;
using Redirepl.Codecs;
using Redirepl.Modes;
using Redirepl.Protocol;
using Redirepl.Rendering;
using Redirepl.Repl;

using var interrupt = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    interrupt.Cancel();
};

var parser = new RedireplCommandLine();
ParseResult parseResult = parser.Parse(args);

if (parseResult.Errors.Count > 0)
{
    foreach (ParseError parseError in parseResult.Errors)
    {
        Console.Error.WriteLine($"redirepl: {parseError.Message}");
    }

    return ExitCodes.Usage;
}

// --help, --version and the [suggest] directive all bind an action; let the library run it.
if (parseResult.Action is not null)
{
    return parseResult.Invoke();
}

if (!parser.TryBind(parseResult, out RedireplOptions options, out string bindError))
{
    Console.Error.WriteLine($"redirepl: {bindError}");
    return ExitCodes.Usage;
}

if (options.Connection.Password is not null && options.PasswordCameFromCommandLine && !options.NoAuthWarning)
{
    Console.Error.WriteLine(
        "Warning: Using a password with '-a' or '-u' option on the command line interface may not be safe.");
}

try
{
    return await (options.Mode switch
    {
        RedireplMode.Scan => ScanRunner.RunAsync(options, interrupt.Token),
        RedireplMode.Stat => StatRunner.RunAsync(options, interrupt.Token),
        RedireplMode.Latency => LatencyRunner.RunAsync(options, interrupt.Token),
        RedireplMode.LatencyDist => LatencyDistRunner.RunAsync(options, interrupt.Token),
        RedireplMode.BigKeys or RedireplMode.MemKeys => BigKeysRunner.RunAsync(options, interrupt.Token),
        _ when options.Command.Length > 0 => OneShotRunner.RunAsync(options, interrupt.Token),

        // No command: a script on stdin, or the interactive prompt.
        _ when Console.IsInputRedirected => BatchRunner.RunAsync(options, interrupt.Token),
        _ => RunReplAsync(options, interrupt.Token),
    }).ConfigureAwait(false);
}
catch (RedireplConnectionException ex)
{
    Console.Error.WriteLine($"redirepl: {ex.Message}");
    return ExitCodes.ConnectionFailure;
}
catch (RespProtocolException ex)
{
    Console.Error.WriteLine($"redirepl: protocol error: {ex.Message}");
    return ExitCodes.ConnectionFailure;
}
catch (OperationCanceledException) when (interrupt.IsCancellationRequested)
{
    // Ctrl+C. System.CommandLine swallows this into a bare exit code (dotnet/command-line-api#2808),
    // so it is handled here instead.
    return 130;
}
catch (CodecException ex)
{
    // An encode chain that cannot be applied is fatal: better to store nothing than the
    // wrong bytes (DESIGN.md §9.4).
    Console.Error.WriteLine($"redirepl: {ex.Message}");
    return ExitCodes.Error;
}
catch (IOException ex)
{
    Console.Error.WriteLine($"redirepl: {ex.Message}");
    return ExitCodes.Error;
}

static async Task<int> RunReplAsync(RedireplOptions options, CancellationToken cancellationToken)
{
    using var sink = new OutputSink(Console.OpenStandardOutput());
    bool colors = !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null;

    await using var session = new ReplSession(options, sink, colors);
    return await session.RunAsync(cancellationToken).ConfigureAwait(false);
}
