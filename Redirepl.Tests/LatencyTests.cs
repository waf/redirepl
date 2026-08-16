using System.Text.Json;
using System.Text.RegularExpressions;
using Redirepl.Cli;
using Redirepl.Modes;
using Redirepl.Rendering;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// The latency modes (DESIGN.md §6): <c>--latency</c>, <c>--latency-history</c>,
/// <c>--latency-percentiles</c> and <c>--latency-dist</c>.
/// </summary>
/// <remarks>
/// Latency values are timing-dependent, so the assertions pin <em>shape</em> — field counts,
/// separators, labels, ordering invariants like min ≤ p50 ≤ max — rather than numbers. The one
/// thing that can be pinned exactly is the <c>--latency-dist</c> legend, which redis-cli also uses
/// as the specification of its own bucket table.
/// </remarks>
public sealed class LatencyTests
{
    /// <summary>Written as a code point so no escape byte ends up raw in this file.</summary>
    private const char Escape = (char)0x1b;

    [RedisFact]
    public async Task Latency_samples_for_one_interval_then_exits_when_output_is_redirected()
    {
        RedireplResult result = await RedireplProcess.RunAsync(Args("--latency", "-i", "0.3"));

        Assert.Equal(0, result.ExitCode);

        // min max avg count, then one field per default percentile (50, 99, 99.9).
        string[] fields = result.Stdout.TrimEnd('\n').Split(' ');
        Assert.Equal(7, fields.Length);
        Assert.True(double.Parse(fields[0]) <= double.Parse(fields[1]), "min must not exceed max");
        Assert.True(long.Parse(fields[3]) > 0, "at least one sample must have been taken");
    }

    [RedisFact]
    public async Task Latency_csv_uses_commas_and_json_uses_a_document()
    {
        RedireplResult csv = await RedireplProcess.RunAsync(Args("--latency", "--csv", "-i", "0.3"));
        Assert.Equal(7, csv.Stdout.TrimEnd('\n').Split(',').Length);

        RedireplResult json = await RedireplProcess.RunAsync(Args("--latency", "--json", "-i", "0.3"));
        using JsonDocument document = JsonDocument.Parse(json.Stdout);
        JsonElement root = document.RootElement;

        Assert.True(root.GetProperty("count").GetInt64() > 0);
        Assert.True(root.GetProperty("min").GetDouble() <= root.GetProperty("max").GetDouble());
        Assert.Equal(
            ["50", "99", "99.9"],
            root.GetProperty("percentiles").EnumerateObject().Select(p => p.Name));
    }

    [RedisFact]
    public async Task Percentile_labels_are_echoed_exactly_as_typed()
    {
        // 99.90 and 99.9 name the same percentile; the label has to read back the way it was
        // written, which is why the list is kept as text rather than parsed to doubles.
        RedireplResult result = await RedireplProcess.RunAsync(
            Args("--latency", "--json", "--latency-percentiles", "50, 99.90", "-i", "0.3"));

        using JsonDocument document = JsonDocument.Parse(result.Stdout);
        Assert.Equal(
            ["50", "99.90"],
            document.RootElement.GetProperty("percentiles").EnumerateObject().Select(p => p.Name));
    }

    [RedisFact]
    public async Task Latency_history_keeps_going_with_one_line_per_window()
    {
        using RedireplStream latency = RedireplProcess.Start(Args("--latency-history", "-i", "0.25"));

        string[] lines = await latency.ReadLinesAsync(3);

        foreach (string line in lines)
        {
            string[] fields = line.Split(' ');
            Assert.Equal(7, fields.Length);

            // Each window is measured from scratch, so its own min/max bound its percentiles.
            double min = double.Parse(fields[0]);
            double max = double.Parse(fields[1]);
            Assert.InRange(double.Parse(fields[4]), min, max);
        }
    }

    [RedisFact]
    public async Task Latency_dist_prints_the_legend_then_a_bucket_line_per_window()
    {
        using RedireplStream dist = RedireplProcess.Start(Args("--latency-dist", "-i", "0.3"));

        Assert.Equal(
        [
            "---------------------------------------------",
            ". - * #          .01 .125 .25 .5 milliseconds",
            "1,2,3,...,9      from 1 to 9     milliseconds",
            "A,B,C,D,E        10,20,30,40,50  milliseconds",
            "F,G,H,I,J        .1,.2,.3,.4,.5       seconds",
            "K,L,M,N,O,P,Q,?  1,2,4,8,16,30,60,>60 seconds",
        ],
            await dist.ReadLinesAsync(6));

        string ramp = await dist.ReadLineAsync();
        Assert.StartsWith("From 0 to 100%: ", ramp);

        // The recovered colour palette ends in a green-to-red ramp; the mono one does not.
        Assert.Contains($"{Escape}[48;5;196m", ramp);
        Assert.Equal("---------------------------------------------", await dist.ReadLineAsync());

        string samples = await dist.ReadLineAsync();

        // Black foreground first, so every character stays readable against the ramp.
        Assert.StartsWith($"{Escape}[38;5;0m", samples);

        // With the colour changes stripped, exactly one cell per bucket, in legend order.
        string plain = Regex.Replace(samples, $"{Escape}\\[[0-9;]*m", "");
        Assert.StartsWith(".-*#123456789ABCDEFGHIJKLMNOPQ?", plain);
        Assert.Matches(@" -- \d+\.\d\d seconds range$", plain);
    }

    [RedisFact]
    public async Task Mono_selects_the_greyscale_palette()
    {
        using RedireplStream dist = RedireplProcess.Start(Args("--latency-dist", "--mono", "-i", "0.3"));

        await dist.ReadLinesAsync(6);
        string ramp = await dist.ReadLineAsync();

        Assert.DoesNotContain($"{Escape}[48;5;196m", ramp);
        Assert.Contains($"{Escape}[48;5;253m", ramp);
    }

    [Theory]
    [InlineData(OutputFormat.Tty, "min: 1.000, max: 3.000, avg: 2.000 (3 samples), p50: 2.000, p99: 3.000")]
    [InlineData(OutputFormat.Raw, "1.000 3.000 2.000 3 2.000 3.000")]
    [InlineData(OutputFormat.Csv, "1.000,3.000,2.000,3,2.000,3.000")]
    [InlineData(OutputFormat.Json,
        "{\"min\": 1.000, \"max\": 3.000, \"avg\": 2.000, \"count\": 3, " +
        "\"percentiles\": {\"50\": 2.000, \"99\": 3.000}}")]
    public void Each_output_format_has_its_own_line_shape(OutputFormat format, string expected)
    {
        // The terminal shape is otherwise unreachable: a test process always has redirected stdout.
        var histogram = new LatencyHistogram();
        histogram.Add(1000);
        histogram.Add(2000);
        histogram.Add(3000);

        Assert.Equal(expected, LatencyRunner.Format(format, histogram, ["50", "99"]));
    }

    [Fact]
    public void The_histogram_reports_percentiles_across_both_resolution_tiers()
    {
        var histogram = new LatencyHistogram();
        for (int i = 1; i <= 100; i++)
        {
            histogram.Add(i);
        }

        Assert.Equal(100, histogram.Count);
        Assert.Equal(1, histogram.MinMicroseconds);
        Assert.Equal(100, histogram.MaxMicroseconds);
        Assert.Equal(50.5, histogram.AverageMicroseconds, 3);
        Assert.Equal(50, histogram.PercentileMicroseconds(50));
        Assert.Equal(99, histogram.PercentileMicroseconds(99));
        Assert.Equal(100, histogram.PercentileMicroseconds(100));

        // A sample past the fine tier lands in a millisecond bucket, reported at its upper edge so
        // the percentile is never understated.
        histogram.Add(250_000);
        Assert.Equal(250_999, histogram.PercentileMicroseconds(100));

        histogram.Reset();
        Assert.Equal(0, histogram.Count);
        Assert.Equal(0, histogram.PercentileMicroseconds(99));
    }

    [Theory]
    [InlineData(0, '.')]
    [InlineData(10, '.')]
    [InlineData(11, '-')]
    [InlineData(500, '#')]
    [InlineData(501, '1')]
    [InlineData(9_000, '9')]
    [InlineData(10_000, 'A')]
    [InlineData(50_000, 'E')]
    [InlineData(100_000, 'F')]
    [InlineData(500_000, 'J')]
    [InlineData(60_000_000, 'Q')]
    [InlineData(60_000_001, '?')]
    public void Latency_buckets_follow_the_legend(long microseconds, char expected)
    {
        // The legend is the specification, so this table is read straight off it.
        Assert.Equal(expected, ". -*#123456789ABCDEFGHIJKLMNOPQ?"
            .Replace(" ", "")[LatencyDistRunner.BucketOf(microseconds)]);
    }

    [Theory]
    [InlineData("abc", "Invalid percentile 'abc'")]
    [InlineData("50,101", "Invalid percentile '101'")]
    [InlineData("-1", "Invalid percentile '-1'")]
    [InlineData(",", "Invalid --latency-percentiles list.")]
    public void A_bad_percentile_list_is_a_usage_error(string list, string expected)
    {
        var parser = new RedireplCommandLine();

        Assert.False(parser.TryBind(
            parser.Parse(["--latency", "--latency-percentiles", list]), out _, out string error));
        Assert.Contains(expected, error);
    }

    [Fact]
    public void Latency_history_implies_latency_and_the_modes_are_exclusive()
    {
        var parser = new RedireplCommandLine();

        Assert.True(parser.TryBind(parser.Parse(["--latency-history"]), out RedireplOptions options, out _));
        Assert.Equal(RedireplMode.Latency, options.Mode);
        Assert.True(options.LatencyHistory);

        Assert.False(parser.TryBind(parser.Parse(["--latency", "--latency-dist"]), out _, out string error));
        Assert.Contains("separate modes", error);
    }

    private static string[] Args(params string[] args) =>
        ["-h", RedisAvailability.Host, "-p", RedisAvailability.Port.ToString(),
         "-n", RedisAvailability.Database.ToString(), .. args];
}
