using System.CommandLine;
using System.CommandLine.Parsing;
using Redic.Cli;
using Redic.Codecs;
using Redic.Modes;
using Redic.Protocol;
using Redic.Rendering;
using Redic.Repl;

namespace Redic;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        using var interrupt = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            interrupt.Cancel();
        };

        var parser = new RedicCommandLine();
        ParseResult parseResult = parser.Parse(args);

        if (parseResult.Errors.Count > 0)
        {
            foreach (ParseError parseError in parseResult.Errors)
            {
                Console.Error.WriteLine($"redic: {parseError.Message}");
            }

            return ExitCodes.Usage;
        }

        // --help, --version and the [suggest] directive all bind an action; let the library run it.
        if (parseResult.Action is not null)
        {
            return parseResult.Invoke();
        }

        if (!parser.TryBind(parseResult, out RedicOptions options, out string bindError))
        {
            Console.Error.WriteLine($"redic: {bindError}");
            return ExitCodes.Usage;
        }

        if (options.Password is not null && options.PasswordCameFromCommandLine && !options.NoAuthWarning)
        {
            Console.Error.WriteLine(
                "Warning: Using a password with '-a' or '-u' option on the command line interface may not be safe.");
        }

        try
        {
            switch (options.Mode)
            {
                case RedicMode.Scan:
                    return await ScanRunner.RunAsync(options, interrupt.Token).ConfigureAwait(false);
                case RedicMode.Stat:
                    return await StatRunner.RunAsync(options, interrupt.Token).ConfigureAwait(false);
                case RedicMode.Latency:
                    return await LatencyRunner.RunAsync(options, interrupt.Token).ConfigureAwait(false);
                case RedicMode.LatencyDist:
                    return await LatencyDistRunner.RunAsync(options, interrupt.Token).ConfigureAwait(false);
                case RedicMode.BigKeys:
                case RedicMode.MemKeys:
                    return await BigKeysRunner.RunAsync(options, interrupt.Token).ConfigureAwait(false);
            }

            if (options.Command.Length > 0)
            {
                return await OneShotRunner.RunAsync(options, interrupt.Token).ConfigureAwait(false);
            }

            // No command: a script on stdin, or the interactive prompt.
            return Console.IsInputRedirected
                ? await BatchRunner.RunAsync(options, interrupt.Token).ConfigureAwait(false)
                : await RunReplAsync(options, interrupt.Token).ConfigureAwait(false);
        }
        catch (RedicConnectionException ex)
        {
            Console.Error.WriteLine($"redic: {ex.Message}");
            return ExitCodes.ConnectionFailure;
        }
        catch (RespProtocolException ex)
        {
            Console.Error.WriteLine($"redic: protocol error: {ex.Message}");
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
            Console.Error.WriteLine($"redic: {ex.Message}");
            return ExitCodes.Error;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"redic: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    private static async Task<int> RunReplAsync(RedicOptions options, CancellationToken cancellationToken)
    {
        using var sink = new OutputSink(Console.OpenStandardOutput());
        bool colors = !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null;

        await using var session = new ReplSession(options, sink, colors);
        return await session.RunAsync(cancellationToken).ConfigureAwait(false);
    }
}
