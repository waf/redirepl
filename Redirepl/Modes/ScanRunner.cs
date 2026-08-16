using System.Buffers;
using Redirepl.Cli;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Modes;

/// <summary>
/// <c>--scan</c>: walks the keyspace with <c>SCAN</c> and prints one key per line
/// (DESIGN.md §6).
/// </summary>
/// <remarks>
/// Keys are printed bare, or <c>sdscatrepr</c>-quoted under <c>--no-raw</c> — <c>--json</c> and
/// <c>--csv</c> do not apply, matching redis-cli, whose scan mode only distinguishes "human" from
/// everything else. The cursor is carried as text because it is an unsigned 64-bit value that a
/// signed <see cref="long"/> cannot always hold.
/// </remarks>
internal static class ScanRunner
{
    public static async Task<int> RunAsync(RedireplOptions options, CancellationToken cancellationToken)
    {
        using OutputSink sink = OutputTarget.CreateSink(options);
        bool quoted = options.ResolveFormat() == OutputFormat.Tty;

        await using RespConnection connection = await RespConnection
            .ConnectAsync(options.ToConnectionOptions(), cancellationToken)
            .ConfigureAwait(false);

        string cursor = "0";
        do
        {
            RespValue reply = await connection
                .ExecuteToValueAsync(BuildScan(cursor, options), cancellationToken)
                .ConfigureAwait(false);

            if (reply.IsError)
            {
                sink.Flush();
                Console.Error.WriteLine($"redirepl: SCAN error: {reply.Text}");
                return ExitCodes.Error;
            }

            if (reply.Items is not { Length: 2 })
            {
                sink.Flush();
                Console.Error.WriteLine("redirepl: SCAN did not return a cursor and a key list.");
                return ExitCodes.Error;
            }

            cursor = reply.Items[0].Text;
            foreach (RespValue key in reply.Items[1].Items ?? [])
            {
                if (quoted)
                {
                    RedisRepr.WriteQuoted(sink, new ReadOnlySequence<byte>(key.Bytes));
                }
                else
                {
                    sink.Write(key.Bytes.Span);
                }

                sink.WriteByte((byte)'\n');
            }

            // Flushed per batch so `redirepl --scan | head` behaves, and a long scan shows progress.
            sink.Flush();
        }
        while (cursor != "0" && !cancellationToken.IsCancellationRequested);

        return ExitCodes.Ok;
    }

    private static List<CommandArg> BuildScan(string cursor, RedireplOptions options)
    {
        List<CommandArg> args = [CommandArg.Text("SCAN"), CommandArg.Text(cursor)];

        if (options.ScanPattern is { } pattern)
        {
            args.Add(CommandArg.Text("MATCH"));
            args.Add(new CommandArg(pattern));
        }

        args.Add(CommandArg.Text("COUNT"));
        args.Add(CommandArg.Text(options.ScanCount.ToString()));
        return args;
    }
}
