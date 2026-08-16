using System.Globalization;
using Redirepl.Cli;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Modes;

/// <summary>
/// <c>--stat</c>: one line of rolling server statistics per interval, from <c>INFO</c>
/// (DESIGN.md §6).
/// </summary>
/// <remarks>
/// The layout is redis-cli's, down to the column widths — the header and the six field widths were
/// read out of redis-cli 8.10.0 and line up exactly, including the single spaces that separate the
/// clients and connections columns from the ones before them. Anyone who greps or eyeballs this
/// output today should not have to relearn it.
/// </remarks>
internal static class StatRunner
{
    private const string HeaderRule =
        "------- data ------ --------------------- load -------------------- - child -";

    private const string HeaderColumns =
        "keys       mem      clients blocked requests            connections          ";

    /// <summary>Lines between repeats of the header, so it stays visible in a long run.</summary>
    private const int HeaderInterval = 20;

    public static async Task<int> RunAsync(RedireplOptions options, CancellationToken cancellationToken)
    {
        using OutputSink sink = OutputTarget.CreateSink(options);

        await using RespConnection connection = await RespConnection
            .ConnectAsync(options.Connection, cancellationToken)
            .ConfigureAwait(false);

        TimeSpan interval = TimeSpan.FromSeconds(options.Interval > 0 ? options.Interval : 1);
        long previousRequests = 0;

        for (long iteration = 0; !cancellationToken.IsCancellationRequested; iteration++)
        {
            if (iteration > 0)
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }

            RespValue reply = await connection
                .ExecuteToValueAsync([CommandArg.Text("INFO")], cancellationToken)
                .ConfigureAwait(false);

            if (reply.IsError)
            {
                sink.Flush();
                Console.Error.WriteLine($"redirepl: INFO error: {reply.Text}");
                return ExitCodes.Error;
            }

            if (iteration % HeaderInterval == 0)
            {
                sink.WriteText(HeaderRule);
                sink.WriteByte((byte)'\n');
                sink.WriteText(HeaderColumns);
                sink.WriteByte((byte)'\n');
            }

            long requests = Field(reply.Text, "total_commands_processed") ?? 0;
            sink.WriteText(FormatLine(
                reply.Text,
                requests,
                delta: iteration == 0 ? 0 : requests - previousRequests));
            previousRequests = requests;

            // Flushed per line: the whole point is watching numbers move.
            sink.Flush();
        }

        return ExitCodes.Ok;
    }

    /// <summary>Internal so the benchmarks can time it against a real INFO reply.</summary>
    internal static string FormatLine(string info, long requests, long delta)
    {
        string keys = SumKeyspace(info).ToString(CultureInfo.InvariantCulture);
        string memory = BytesToHuman(Field(info, "used_memory") ?? 0);
        string clients = (Field(info, "connected_clients") ?? 0).ToString(CultureInfo.InvariantCulture);
        string blocked = (Field(info, "blocked_clients") ?? 0).ToString(CultureInfo.InvariantCulture);
        string connections = (Field(info, "total_connections_received") ?? 0).ToString(CultureInfo.InvariantCulture);

        return $"{keys,-11}{memory,-8} {clients,-8}{blocked,-8}" +
               $"{$"{requests} (+{delta})",-19} {connections,-12}{DescribeChild(info)}\n";
    }

    /// <summary>The trailing marker for a background job, blank when the server is idle.</summary>
    private static string DescribeChild(string info)
    {
        int state = 0;
        state |= (Field(info, "bgsave_in_progress") ?? 0) != 0 ? 1 : 0;
        state |= (Field(info, "aof_rewrite_in_progress") ?? 0) != 0 ? 2 : 0;
        state |= (Field(info, "loading") ?? 0) != 0 ? 4 : 0;

        return state switch
        {
            1 => "SAVE",
            2 => "AOF",
            3 => "SAVE+AOF",
            4 => "LOAD",
            _ => "",
        };
    }

    /// <summary>Total keys across every database, from the <c>dbN:keys=…</c> lines.</summary>
    private static long SumKeyspace(string info)
    {
        long total = 0;
        for (int database = 0; database < 20; database++)
        {
            total += Field(info, $"db{database}:keys") ?? 0;
        }

        return total;
    }

    /// <summary>
    /// Reads a numeric <c>INFO</c> field. The separator is skipped rather than matched, because it
    /// is <c>:</c> for a top-level field and <c>=</c> inside a keyspace line.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The substring search is deliberate, and load-bearing.</b> This is redis-cli's own
    /// <c>getLongInfoField</c>, which is a <c>strstr</c>, and two of the names it is called with do
    /// not exist as fields at all:
    /// </para>
    /// <list type="bullet">
    /// <item><c>bgsave_in_progress</c> — a real <c>INFO</c> has only <c>rdb_bgsave_in_progress</c>,
    /// which this matches inside;</item>
    /// <item><c>loading</c> — matches <c>loading:0</c> only because it is emitted one line before
    /// <c>async_loading:0</c>.</item>
    /// </list>
    /// <para>
    /// Both were read out of redis-cli 8.10.0's own format strings. An "obvious" rewrite to an
    /// exact per-line lookup would make the SAVE indicator permanently off, so it would be a silent
    /// deviation rather than a fix. It is also not worth doing for speed: a whole <c>--stat</c> line
    /// costs ~8 µs against a real INFO, once per interval.
    /// </para>
    /// </remarks>
    private static long? Field(string info, string name)
    {
        int index = info.IndexOf(name, StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }

        int start = index + name.Length + 1;
        int end = start;
        if (end < info.Length && info[end] == '-')
        {
            end++;
        }

        while (end < info.Length && char.IsAsciiDigit(info[end]))
        {
            end++;
        }

        return long.TryParse(info.AsSpan(start, end - start), CultureInfo.InvariantCulture, out long value)
            ? value
            : null;
    }

    /// <summary>redis-cli's <c>bytesToHuman</c>: two decimals and a single-letter unit.</summary>
    /// <remarks>Internal so the unit thresholds can be pinned; a live server only ever shows one.</remarks>
    internal static string BytesToHuman(long bytes)
    {
        string sign = bytes < 0 ? "-" : "";
        double magnitude = Math.Abs((double)bytes);

        if (magnitude < 1024)
        {
            return $"{sign}{(long)magnitude}B";
        }

        ReadOnlySpan<string> units = ["K", "M", "G", "T"];
        double divisor = 1024;

        for (int i = 0; i < units.Length; i++, divisor *= 1024)
        {
            // The last unit has no upper bound, so a hypothetical petabyte still gets a number.
            if (magnitude < divisor * 1024 || i == units.Length - 1)
            {
                return string.Create(
                    CultureInfo.InvariantCulture, $"{sign}{magnitude / divisor:0.00}{units[i]}");
            }
        }

        return $"{sign}{(long)magnitude}B";
    }
}
