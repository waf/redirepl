using System.Diagnostics;
using System.Globalization;
using System.Text;
using Redirepl.Cli;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Modes;

/// <summary>
/// <c>--latency</c> and <c>--latency-history</c>: round-trip latency sampled with <c>PING</c>
/// (DESIGN.md §6).
/// </summary>
/// <remarks>
/// <para>
/// Every output shape here was read out of redis-cli 8.10.0's own format strings, including the
/// cursor-to-column-0 and clear-line pair that rewrites the line in place on a terminal, and the
/// trailing <c>-- N seconds range</c> that closes a history window.
/// </para>
/// <para>
/// The one behaviour worth stating plainly, because it is surprising: with <c>--latency</c> and a
/// redirected stdout, redis-cli samples for one interval, prints a single line and exits. That is
/// what makes <c>redirepl --latency --csv</c> usable in a script rather than something you have to
/// kill. <c>--latency-history</c> keeps going either way, one line per window.
/// </para>
/// </remarks>
internal static class LatencyRunner
{
    /// <summary>Gap between samples, matching redis-cli's LATENCY_SAMPLE_RATE.</summary>
    private static readonly TimeSpan SampleRate = TimeSpan.FromMilliseconds(10);

    /// <summary>redis-cli's LATENCY_HISTORY_DEFAULT_INTERVAL.</summary>
    private static readonly TimeSpan DefaultHistoryWindow = TimeSpan.FromSeconds(15);

    /// <summary>How long <c>--latency</c> samples before printing its one line to a non-terminal.</summary>
    private static readonly TimeSpan DefaultOneShotWindow = TimeSpan.FromSeconds(1);

    /// <summary>
    /// <c>ESC[0G ESC[2K</c> — cursor to column 0, then erase the line. Spelled out as bytes rather
    /// than in a string literal so no escape character ever sits raw in this file.
    /// </summary>
    private static ReadOnlySpan<byte> RewriteLine =>
    [
        0x1b, (byte)'[', (byte)'0', (byte)'G',
        0x1b, (byte)'[', (byte)'2', (byte)'K',
    ];

    public static async Task<int> RunAsync(RedireplOptions options, CancellationToken cancellationToken)
    {
        using OutputSink sink = OutputTarget.CreateSink(options);
        OutputFormat format = options.ResolveFormat();

        await using RespConnection connection = await RespConnection
            .ConnectAsync(options.ToConnectionOptions(), cancellationToken)
            .ConfigureAwait(false);

        TimeSpan window = options.Interval > 0
            ? TimeSpan.FromSeconds(options.Interval)
            : options.LatencyHistory ? DefaultHistoryWindow : DefaultOneShotWindow;

        var histogram = new LatencyHistogram();
        long windowStart = Stopwatch.GetTimestamp();

        // A terminal gets a line rewritten in place; anything else gets whole lines, and plain
        // --latency gets exactly one of them.
        bool inPlace = format == OutputFormat.Tty;
        bool oneShot = !inPlace && !options.LatencyHistory;

        while (!cancellationToken.IsCancellationRequested)
        {
            histogram.Add(await SamplePingAsync(connection, cancellationToken).ConfigureAwait(false));

            TimeSpan elapsed = Stopwatch.GetElapsedTime(windowStart);
            bool windowClosed = elapsed >= window;

            if (inPlace)
            {
                sink.Write(RewriteLine);
                sink.WriteText(Format(format, histogram, options.LatencyPercentiles));
                sink.Flush();
            }

            if (windowClosed)
            {
                if (oneShot)
                {
                    sink.WriteText(Format(format, histogram, options.LatencyPercentiles));
                    sink.WriteByte((byte)'\n');
                    sink.Flush();
                    return ExitCodes.Ok;
                }

                if (options.LatencyHistory)
                {
                    sink.WriteText(inPlace
                        ? $" -- {Fixed(elapsed.TotalSeconds, "0.00")} seconds range"
                        : Format(format, histogram, options.LatencyPercentiles));
                    sink.WriteByte((byte)'\n');
                    sink.Flush();
                    histogram.Reset();
                }

                windowStart = Stopwatch.GetTimestamp();
            }

            await Task.Delay(SampleRate, cancellationToken).ConfigureAwait(false);
        }

        return ExitCodes.Ok;
    }

    /// <summary>Times one <c>PING</c> round trip, in microseconds.</summary>
    private static async ValueTask<long> SamplePingAsync(
        RespConnection connection,
        CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        RespValue reply = await connection
            .ExecuteToValueAsync([CommandArg.Text("PING")], cancellationToken)
            .ConfigureAwait(false);

        if (reply.IsError)
        {
            throw new RedireplConnectionException($"PING failed while sampling latency: {reply.Text}", null);
        }

        return (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    }

    /// <summary>
    /// Renders one sample line. Split out from the loop so every format can be pinned by a test —
    /// the terminal shape in particular is otherwise unreachable from a redirected test process.
    /// </summary>
    internal static string Format(
        OutputFormat format,
        LatencyHistogram histogram,
        IReadOnlyList<string> percentiles)
    {
        string min = Milliseconds(histogram.MinMicroseconds);
        string max = Milliseconds(histogram.MaxMicroseconds);
        string average = Fixed(histogram.AverageMicroseconds / 1000d, "0.000");

        var text = new StringBuilder();
        switch (format)
        {
            case OutputFormat.Csv:
                text.Append($"{min},{max},{average},{histogram.Count}");
                foreach (string percentile in percentiles)
                {
                    text.Append($",{Percentile(histogram, percentile)}");
                }

                break;

            case OutputFormat.Json:
            case OutputFormat.QuotedJson:
                text.Append($"{{\"min\": {min}, \"max\": {max}, \"avg\": {average}, \"count\": {histogram.Count}");
                if (percentiles.Count > 0)
                {
                    text.Append(", \"percentiles\": {");
                    for (int i = 0; i < percentiles.Count; i++)
                    {
                        text.Append(i == 0 ? "" : ", ");
                        text.Append($"\"{percentiles[i]}\": {Percentile(histogram, percentiles[i])}");
                    }

                    text.Append('}');
                }

                text.Append('}');
                break;

            case OutputFormat.Tty:
                text.Append($"min: {min}, max: {max}, avg: {average} ({histogram.Count} samples)");
                foreach (string percentile in percentiles)
                {
                    text.Append($", p{percentile}: {Percentile(histogram, percentile)}");
                }

                break;

            default:
                text.Append($"{min} {max} {average} {histogram.Count}");
                foreach (string percentile in percentiles)
                {
                    text.Append($" {Percentile(histogram, percentile)}");
                }

                break;
        }

        return text.ToString();
    }

    private static string Percentile(LatencyHistogram histogram, string percentile) =>
        Milliseconds(histogram.PercentileMicroseconds(
            double.Parse(percentile, CultureInfo.InvariantCulture)));

    private static string Milliseconds(long microseconds) => Fixed(microseconds / 1000d, "0.000");

    private static string Fixed(double value, string format) =>
        value.ToString(format, CultureInfo.InvariantCulture);
}
