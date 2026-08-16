using System.Diagnostics;
using System.Globalization;
using Redirepl.Cli;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Modes;

/// <summary>
/// <c>--latency-dist</c>: a coloured character per latency bucket, one line per interval
/// (DESIGN.md §6).
/// </summary>
/// <remarks>
/// <para>
/// The legend below is redis-cli 8.10.0's verbatim, and it doubles as the specification: every
/// bucket boundary and character in <see cref="Buckets"/> is read straight off it. The two 256-colour
/// palettes were recovered from the redis-cli binary rather than reconstructed, which was worth
/// doing — the colour ramp is a green-to-red heat scale
/// (…144, 143, 142, 184, 226, 214, 208, 202, 196), not the greyscale-into-yellow one it is easy to
/// assume from the mono variant sitting next to it.
/// </para>
/// <para>
/// Intensity is scaled by each bucket's <em>share</em> of the interval's samples, not by its raw
/// count, so the picture does not change brightness just because the request rate did.
/// </para>
/// </remarks>
internal static class LatencyDistRunner
{
    private static readonly TimeSpan SampleRate = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound in microseconds (0 = the overflow bucket) and its legend character.</summary>
    private static readonly (long Maximum, char Character)[] Buckets =
    [
        (10, '.'), (125, '-'), (250, '*'), (500, '#'),
        (1_000, '1'), (2_000, '2'), (3_000, '3'), (4_000, '4'), (5_000, '5'),
        (6_000, '6'), (7_000, '7'), (8_000, '8'), (9_000, '9'),
        (10_000, 'A'), (20_000, 'B'), (30_000, 'C'), (40_000, 'D'), (50_000, 'E'),
        (100_000, 'F'), (200_000, 'G'), (300_000, 'H'), (400_000, 'I'), (500_000, 'J'),
        (1_000_000, 'K'), (2_000_000, 'L'), (4_000_000, 'M'), (8_000_000, 'N'),
        (16_000_000, 'O'), (30_000_000, 'P'), (60_000_000, 'Q'),
        (0, '?'),
    ];

    private static readonly int[] ColorPalette =
        [0, 233, 234, 235, 237, 239, 241, 243, 245, 247, 144, 143, 142, 184, 226, 214, 208, 202, 196];

    private static readonly int[] MonoPalette =
        [0, 233, 234, 235, 237, 239, 241, 243, 245, 247, 249, 251, 253];

    private static readonly string[] Legend =
    [
        "---------------------------------------------",
        ". - * #          .01 .125 .25 .5 milliseconds",
        "1,2,3,...,9      from 1 to 9     milliseconds",
        "A,B,C,D,E        10,20,30,40,50  milliseconds",
        "F,G,H,I,J        .1,.2,.3,.4,.5       seconds",
        "K,L,M,N,O,P,Q,?  1,2,4,8,16,30,60,>60 seconds",
    ];

    public static async Task<int> RunAsync(RedireplOptions options, CancellationToken cancellationToken)
    {
        using OutputSink sink = OutputTarget.CreateSink(options);
        int[] palette = options.Mono ? MonoPalette : ColorPalette;

        await using RespConnection connection = await RespConnection
            .ConnectAsync(options.ToConnectionOptions(), cancellationToken)
            .ConfigureAwait(false);

        WriteLegend(sink, palette);

        TimeSpan window = options.Interval > 0 ? TimeSpan.FromSeconds(options.Interval) : DefaultWindow;
        long[] counts = new long[Buckets.Length];
        long windowStart = Stopwatch.GetTimestamp();
        long total = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            counts[BucketOf(await SamplePingAsync(connection, cancellationToken).ConfigureAwait(false))]++;
            total++;

            TimeSpan elapsed = Stopwatch.GetElapsedTime(windowStart);
            if (elapsed >= window)
            {
                WriteSamples(sink, palette, counts, total, elapsed);
                Array.Clear(counts);
                total = 0;
                windowStart = Stopwatch.GetTimestamp();
            }

            await Task.Delay(SampleRate, cancellationToken).ConfigureAwait(false);
        }

        return ExitCodes.Ok;
    }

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

    /// <summary>The first bucket whose upper bound covers this latency; the last one catches the rest.</summary>
    internal static int BucketOf(long microseconds)
    {
        for (int i = 0; i < Buckets.Length; i++)
        {
            if (Buckets[i].Maximum == 0 || microseconds <= Buckets[i].Maximum)
            {
                return i;
            }
        }

        return Buckets.Length - 1;
    }

    internal static void WriteLegend(OutputSink sink, int[] palette)
    {
        foreach (string line in Legend)
        {
            sink.WriteText(line);
            sink.WriteByte((byte)'\n');
        }

        sink.WriteText("From 0 to 100%: ");
        for (int i = 0; i < 20; i++)
        {
            WriteBackground(sink, palette[i * palette.Length / 20]);
            sink.WriteByte((byte)' ');
        }

        WriteReset(sink);
        sink.WriteByte((byte)'\n');
        sink.WriteText(Legend[0]);
        sink.WriteByte((byte)'\n');
        sink.Flush();
    }

    private static void WriteSamples(OutputSink sink, int[] palette, long[] counts, long total, TimeSpan elapsed)
    {
        // Black foreground, so the character stays readable against every background in the ramp.
        WriteForeground(sink, 0);

        for (int i = 0; i < Buckets.Length; i++)
        {
            int index = total == 0
                ? 0
                : (int)Math.Ceiling((double)counts[i] / total * (palette.Length - 1));

            WriteBackground(sink, palette[Math.Clamp(index, 0, palette.Length - 1)]);
            sink.WriteByte((byte)Buckets[i].Character);
        }

        WriteReset(sink);
        sink.WriteText($" -- {elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)} seconds range");
        sink.WriteByte((byte)'\n');
        sink.Flush();
    }

    private static void WriteBackground(OutputSink sink, int color) => WriteSgr(sink, "48;5;", color);

    private static void WriteForeground(OutputSink sink, int color) => WriteSgr(sink, "38;5;", color);

    /// <summary>Writes <c>ESC[&lt;prefix&gt;&lt;color&gt;m</c> without an escape byte in the source.</summary>
    private static void WriteSgr(OutputSink sink, string prefix, int color)
    {
        sink.WriteByte(0x1b);
        sink.WriteByte((byte)'[');
        sink.WriteText(prefix);
        sink.WriteInt64(color);
        sink.WriteByte((byte)'m');
    }

    private static void WriteReset(OutputSink sink)
    {
        sink.WriteByte(0x1b);
        sink.Write("[0m"u8);
    }
}
