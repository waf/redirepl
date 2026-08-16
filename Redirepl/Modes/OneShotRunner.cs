using Redirepl.Cli;
using Redirepl.Codecs;
using Redirepl.Protocol;
using Redirepl.Rendering;
using System.Text;

namespace Redirepl.Modes;

/// <summary>
/// Runs a single command (optionally repeated with <c>-r</c>/<c>-i</c>) and renders its replies —
/// the Phase 1 milestone from DESIGN.md §13.
/// </summary>
internal static class OneShotRunner
{
    public static async Task<int> RunAsync(RedireplOptions options, CancellationToken cancellationToken)
    {
        Stream output = options.OutputFile is { } file
            ? new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read)
            : Console.OpenStandardOutput();

        using var sink = new OutputSink(output, ownsStream: options.OutputFile is not null);

        OutputFormat format = options.ResolveFormat();
        bool colors = format == OutputFormat.Tty &&
                      !Console.IsOutputRedirected &&
                      Environment.GetEnvironmentVariable("NO_COLOR") is null;

        IRespVisitor renderer = ReplyRenderer.Create(
            format, sink, colors, options.MultiBulkDelimiter, options.CommandDelimiter);

        if (options.Decode is { } decode)
        {
            renderer = new DecodingVisitor(renderer, decode, Console.Error);
        }

        using IArgPayload? stdinPayload = await ReadStdinPayloadAsync(options, cancellationToken).ConfigureAwait(false);
        if (!TryBuildCommand(options, stdinPayload, out List<CommandArg> args, out string commandError))
        {
            Console.Error.WriteLine($"redirepl: {commandError}");
            return ExitCodes.Usage;
        }

        ConnectionOptions connectionOptions = options.ToConnectionOptions();
        RespConnection connection = await RespConnection
            .ConnectAsync(connectionOptions, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // Pushes are shown by default only on a terminal: writing them into redirected output
            // or a -o file would corrupt the payload.
            bool showPushes = options.ShowPushes ?? (options.OutputFile is null && !Console.IsOutputRedirected);
            connection.PushVisitor = showPushes ? new PushPrefixVisitor(renderer, sink) : null;

            if (StreamingMode.IsStreaming(options.Command[0]))
            {
                // SUBSCRIBE and MONITOR never finish, so -r/-i and the error-diverting selector
                // below have nothing to act on. The loop's only exit is the Ctrl+C that cancels it,
                // which Program turns into exit code 130.
                await StreamingMode
                    .RunAsync(connection, args, renderer, sink, cancellationToken)
                    .ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            // With -e, a top-level error bypasses the renderer entirely and goes to stderr as its
            // bare message — redis-cli's behaviour, verified against 8.10.0.
            using var stderrSink = new OutputSink(Console.OpenStandardError());
            var errorRenderer = new ErrorStreamRenderer(stderrSink);
            Func<RespType, IRespVisitor> selectVisitor = type =>
                options.ExitOnError && type.IsError() ? errorRenderer : renderer;

            bool sawError = false;
            for (long iteration = 0; options.Repeat < 0 || iteration < options.Repeat; iteration++)
            {
                if (iteration > 0 && options.Interval > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(options.Interval), cancellationToken).ConfigureAwait(false);
                }

                RespType type;
                if (options.Cluster)
                {
                    // The redirect notice is interactive-only, so nothing is printed here — a
                    // script's stdout stays payload-only.
                    ClusterResult result = await ClusterRedirect.ExecuteAsync(
                        connection, args, selectVisitor,
                        (host, port) => ReconnectAsync(connectionOptions, host, port, showPushes,
                            renderer, sink, cancellationToken),
                        onRedirect: null,
                        cancellationToken).ConfigureAwait(false);

                    connection = result.Connection;
                    type = result.Type;
                }
                else
                {
                    type = await connection.ExecuteAsync(args, selectVisitor, cancellationToken)
                        .ConfigureAwait(false);
                }

                sink.Flush();

                if (type.IsError())
                {
                    sawError = true;
                    if (options.ExitOnError)
                    {
                        return ExitCodes.Error;
                    }
                }
            }

            return sawError && options.ExitOnError ? ExitCodes.Error : ExitCodes.Ok;
        }
        finally
        {
            // Not `await using`: a -c redirect replaces the connection, so what gets disposed is
            // whichever one the command ended on.
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Opens a connection to a cluster redirect target, keeping the session's settings.</summary>
    private static async Task<RespConnection> ReconnectAsync(
        ConnectionOptions template,
        string host,
        int port,
        bool showPushes,
        IRespVisitor renderer,
        OutputSink sink,
        CancellationToken cancellationToken)
    {
        template.Host = host;
        template.Port = port;
        template.UnixSocket = null;

        RespConnection connection = await RespConnection
            .ConnectAsync(template, cancellationToken)
            .ConfigureAwait(false);

        connection.PushVisitor = showPushes ? new PushPrefixVisitor(renderer, sink) : null;
        return connection;
    }

    private static async ValueTask<IArgPayload?> ReadStdinPayloadAsync(
        RedireplOptions options,
        CancellationToken cancellationToken)
    {
        if (!options.StdinLastArg && options.StdinTag is null)
        {
            return null;
        }

        if (options.Encode.Count > 0)
        {
            // The encoder spools the result itself, so stdin is never buffered twice.
            return await CodecEncoder
                .EncodeAsync(options.Encode, Console.OpenStandardInput(), cancellationToken)
                .ConfigureAwait(false);
        }

        // Buffered up front because RESP bulk strings are length-prefixed, and because -r re-sends
        // the same argument. Spills to a temp file past 64 MiB.
        return await SpooledPayload
            .CreateAsync(Console.OpenStandardInput(), cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool TryBuildCommand(
        RedireplOptions options,
        IArgPayload? stdin,
        out List<CommandArg> args,
        out string error)
    {
        args = [];
        error = "";

        if (options.Command.Length == 0)
        {
            error = "no command given.";
            return false;
        }

        foreach (string word in options.Command)
        {
            args.Add(new CommandArg(Encoding.UTF8.GetBytes(word)));
        }

        if (stdin is null)
        {
            return true;
        }

        if (options.StdinTag is { } tag)
        {
            int index = options.Command.AsSpan().IndexOf(tag);
            if (index < 0)
            {
                error = $"-X tag '{tag}' does not appear in the command.";
                return false;
            }

            args[index] = new CommandArg(stdin);
            return true;
        }

        args.Add(new CommandArg(stdin));
        return true;
    }
}
