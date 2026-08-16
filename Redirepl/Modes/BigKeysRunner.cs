using System.Buffers;
using System.Globalization;
using System.Text;
using Redirepl.Cli;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Modes;

/// <summary>
/// <c>--bigkeys</c> and <c>--memkeys</c>: scan the whole keyspace, reporting the largest key of
/// each type and per-type totals (DESIGN.md §6).
/// </summary>
/// <remarks>
/// <para>
/// Every line was captured from redis-cli 8.10.0 running against a real keyspace, so the column
/// widths, the <c>%05.2f</c> percentages and the pluralisation (including its <c>hashs</c>) match.
/// <c>--bigkeys</c> asks each type its own length command; <c>--memkeys</c> asks
/// <c>MEMORY USAGE</c> for everything and reports bytes throughout.
/// </para>
/// <para>
/// <b>One deliberate deviation.</b> redis-cli emits the two summary blocks in the iteration order
/// of an internal hash table, which is not stable — the same server with the same keys gives
/// <c>lists, hashs, streams, strings, sets, zsets</c> in one run and
/// <c>sets, hashs, lists, streams, strings, zsets</c> in another. redirepl uses a fixed order
/// instead, so successive runs can be diffed against each other.
/// </para>
/// <para>
/// The scan is pipelined: a whole SCAN batch of <c>TYPE</c>s is written before any reply is read,
/// then a whole batch of size commands. That is what keeps the mode usable on a large keyspace
/// without a second connection, and it is why <see cref="RespConnection.SendCommandAsync"/> and
/// <see cref="RespConnection.ReadReplyAsync"/> exist as separate operations.
/// </para>
/// </remarks>
internal static class BigKeysRunner
{
    /// <summary>Insertion order from redis-cli's source, used here as the stable report order.</summary>
    private static readonly TypeInfo[] Types =
    [
        new("string", "STRLEN", "bytes"),
        new("list", "LLEN", "items"),
        new("set", "SCARD", "members"),
        new("hash", "HLEN", "fields"),
        new("zset", "ZCARD", "members"),
        new("stream", "XLEN", "entries"),
    ];

    public static async Task<int> RunAsync(RedireplOptions options, CancellationToken cancellationToken)
    {
        using OutputSink sink = OutputTarget.CreateSink(options);
        bool memkeys = options.Mode == RedireplMode.MemKeys;

        await using RespConnection connection = await RespConnection
            .ConnectAsync(options.ToConnectionOptions(), cancellationToken)
            .ConfigureAwait(false);

        long totalKeys = await DatabaseSizeAsync(connection, cancellationToken).ConfigureAwait(false);
        var stats = new Stats[Types.Length];

        sink.WriteText(
            "\n# Scanning the entire keyspace to find biggest keys as well as\n" +
            "# average sizes per key type.  You can use -i 0.1 to sleep 0.1 sec\n" +
            "# per 100 SCAN commands (not usually needed).\n\n");
        sink.Flush();

        string cursor = "0";
        long sampled = 0;
        long totalKeyLength = 0;

        do
        {
            RespValue batch = await connection
                .ExecuteToValueAsync(BuildScan(cursor, options.ScanCount), cancellationToken)
                .ConfigureAwait(false);

            if (batch.IsError)
            {
                sink.Flush();
                Console.Error.WriteLine($"redirepl: SCAN error: {batch.Text}");
                return ExitCodes.Error;
            }

            cursor = batch.Items![0].Text;
            byte[][] keys = [.. (batch.Items[1].Items ?? []).Select(k => k.Bytes.ToArray())];

            // Computed once per batch, before it is counted — the same point redis-cli takes it.
            double percent = totalKeys == 0 ? 0 : 100d * sampled / totalKeys;

            int[] typeIndexes = await ResolveTypesAsync(connection, keys, cancellationToken).ConfigureAwait(false);
            long[] sizes = await ResolveSizesAsync(
                connection, keys, typeIndexes, memkeys, options.MemkeysSamples, cancellationToken)
                .ConfigureAwait(false);

            for (int i = 0; i < keys.Length; i++)
            {
                if (typeIndexes[i] < 0)
                {
                    // The key was deleted between SCAN and TYPE, or is a type redirepl does not know.
                    continue;
                }

                ref Stats stat = ref stats[typeIndexes[i]];
                sampled++;
                totalKeyLength += keys[i].Length;
                stat.Count++;
                stat.TotalSize += sizes[i];

                if (stat.BiggestKey is null || sizes[i] > stat.BiggestSize)
                {
                    stat.BiggestKey = keys[i];
                    stat.BiggestSize = sizes[i];
                    WriteProgress(sink, percent, Types[typeIndexes[i]], keys[i], sizes[i], memkeys);
                }
            }

            sink.Flush();
        }
        while (cursor != "0" && !cancellationToken.IsCancellationRequested);

        WriteSummary(sink, stats, sampled, totalKeyLength, memkeys);
        return ExitCodes.Ok;
    }

    private static async Task<long> DatabaseSizeAsync(RespConnection connection, CancellationToken cancellationToken)
    {
        RespValue reply = await connection
            .ExecuteToValueAsync([CommandArg.Text("DBSIZE")], cancellationToken)
            .ConfigureAwait(false);

        return reply.IsError ? 0 : reply.Integer;
    }

    /// <summary>Pipelines one <c>TYPE</c> per key, returning an index into <see cref="Types"/> or -1.</summary>
    private static async Task<int[]> ResolveTypesAsync(
        RespConnection connection,
        byte[][] keys,
        CancellationToken cancellationToken)
    {
        foreach (byte[] key in keys)
        {
            await connection
                .SendCommandAsync([CommandArg.Text("TYPE"), new CommandArg(key)], cancellationToken)
                .ConfigureAwait(false);
        }

        int[] indexes = new int[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            var builder = new RespValueBuilder();
            await connection.ReadReplyAsync(builder, cancellationToken).ConfigureAwait(false);
            indexes[i] = builder.Result.IsError ? -1 : IndexOfType(builder.Result.Text);
        }

        return indexes;
    }

    /// <summary>Pipelines the size command for every key whose type is known.</summary>
    private static async Task<long[]> ResolveSizesAsync(
        RespConnection connection,
        byte[][] keys,
        int[] typeIndexes,
        bool memkeys,
        int? samples,
        CancellationToken cancellationToken)
    {
        int pending = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            if (typeIndexes[i] < 0)
            {
                continue;
            }

            await connection
                .SendCommandAsync(BuildSize(keys[i], Types[typeIndexes[i]], memkeys, samples), cancellationToken)
                .ConfigureAwait(false);
            pending++;
        }

        var sizes = new long[keys.Length];
        var replies = new long[pending];
        for (int i = 0; i < pending; i++)
        {
            var builder = new RespValueBuilder();
            await connection.ReadReplyAsync(builder, cancellationToken).ConfigureAwait(false);

            // A key can change type or vanish mid-scan; redis-cli treats that as size 0 too.
            replies[i] = builder.Result.Type == RespType.Integer ? builder.Result.Integer : 0;
        }

        int next = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            if (typeIndexes[i] >= 0)
            {
                sizes[i] = replies[next++];
            }
        }

        return sizes;
    }

    private static List<CommandArg> BuildSize(byte[] key, TypeInfo type, bool memkeys, int? samples)
    {
        if (!memkeys)
        {
            return [CommandArg.Text(type.SizeCommand), new CommandArg(key)];
        }

        List<CommandArg> args = [CommandArg.Text("MEMORY"), CommandArg.Text("USAGE"), new CommandArg(key)];
        if (samples is { } count)
        {
            args.Add(CommandArg.Text("SAMPLES"));
            args.Add(CommandArg.Text(count.ToString(CultureInfo.InvariantCulture)));
        }

        return args;
    }

    private static List<CommandArg> BuildScan(string cursor, int count) =>
    [
        CommandArg.Text("SCAN"), CommandArg.Text(cursor),
        CommandArg.Text("COUNT"), CommandArg.Text(count.ToString(CultureInfo.InvariantCulture)),
    ];

    private static int IndexOfType(string name)
    {
        for (int i = 0; i < Types.Length; i++)
        {
            if (Types[i].Name == name)
            {
                return i;
            }
        }

        return -1;
    }

    private static void WriteProgress(
        OutputSink sink,
        double percent,
        TypeInfo type,
        byte[] key,
        long size,
        bool memkeys)
    {
        sink.WriteText($"[{Percent(percent)}%] Biggest {type.Name,-6} found so far ");
        RedisRepr.WriteQuoted(sink, new ReadOnlySequence<byte>(key));
        sink.WriteText($" with {size} {Unit(type, memkeys)}\n");
    }

    private static void WriteSummary(OutputSink sink, Stats[] stats, long sampled, long totalKeyLength, bool memkeys)
    {
        sink.WriteText("\n-------- summary -------\n\n");
        sink.WriteText($"Sampled {sampled} keys in the keyspace!\n");
        sink.WriteText(
            $"Total key length in bytes is {totalKeyLength} " +
            $"(avg len {Fixed(sampled == 0 ? 0 : (double)totalKeyLength / sampled)})\n");

        sink.WriteText("\n");
        for (int i = 0; i < Types.Length; i++)
        {
            if (stats[i].BiggestKey is not { } key)
            {
                continue;
            }

            sink.WriteText($"Biggest {Types[i].Name,6} found ");
            RedisRepr.WriteQuoted(sink, new ReadOnlySequence<byte>(key));
            sink.WriteText($" has {stats[i].BiggestSize} {Unit(Types[i], memkeys)}\n");
        }

        sink.WriteText("\n");
        for (int i = 0; i < Types.Length; i++)
        {
            double share = sampled == 0 ? 0 : 100d * stats[i].Count / sampled;
            double average = stats[i].Count == 0 ? 0 : (double)stats[i].TotalSize / stats[i].Count;

            // "hashs" is redis-cli's own %ss pluralisation; keeping it means a script that greps
            // for it keeps working.
            sink.WriteText(
                $"{stats[i].Count} {Types[i].Name}s with {stats[i].TotalSize} {Unit(Types[i], memkeys)} " +
                $"({Percent(share)}% of keys, avg size {Fixed(average)})\n");
        }

        sink.Flush();
    }

    private static string Unit(TypeInfo type, bool memkeys) => memkeys ? "bytes" : type.Unit;

    /// <summary>redis-cli's <c>%05.2f</c>: two decimals, zero-padded to five characters.</summary>
    private static string Percent(double value) => value.ToString("00.00", CultureInfo.InvariantCulture);

    private static string Fixed(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private sealed record TypeInfo(string Name, string SizeCommand, string Unit);

    private struct Stats
    {
        public long Count;
        public long TotalSize;
        public byte[]? BiggestKey;
        public long BiggestSize;
    }
}
