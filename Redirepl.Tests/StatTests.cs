using Redirepl.Modes;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// <c>--stat</c>: a line of rolling server statistics per interval (DESIGN.md §6).
/// </summary>
/// <remarks>
/// The mode never exits, so it is driven as a live process and read a line at a time. The column
/// positions are asserted against the header rather than against a captured sample: they are the
/// only thing about this output that a redis-cli user actually depends on, and the widths were read
/// out of redis-cli 8.10.0 to match.
/// </remarks>
[Collection(RedisCollection.Name)]
public sealed class StatTests
{
    private const string HeaderRule =
        "------- data ------ --------------------- load -------------------- - child -";

    private const string HeaderColumns =
        "keys       mem      clients blocked requests            connections          ";

    [RedisFact]
    public async Task Stat_prints_the_header_then_a_line_per_interval()
    {
        using RedireplStream stat = RedireplProcess.Start(Args("--stat", "-i", "0.2"));

        Assert.Equal(HeaderRule, await stat.ReadLineAsync());
        Assert.Equal(HeaderColumns, await stat.ReadLineAsync());

        string first = await stat.ReadLineAsync();
        string second = await stat.ReadLineAsync();

        // The requests column carries a delta, which is zero on the first line because there is
        // nothing to compare against yet.
        Assert.Matches(@"^\d+ \(\+0\)", first[36..].TrimEnd());
        Assert.Matches(@"^\d+ \(\+\d+\)", second[36..].TrimEnd());
    }

    [RedisFact]
    public async Task Every_column_starts_where_the_header_says_it_does()
    {
        using RedireplStream stat = RedireplProcess.Start(Args("--stat", "-i", "0.2"));

        await stat.ReadLineAsync();
        string header = await stat.ReadLineAsync();
        string line = await stat.ReadLineAsync();

        foreach (string column in new[] { "keys", "mem", "clients", "blocked", "requests", "connections" })
        {
            int start = header.IndexOf(column, StringComparison.Ordinal);

            // A value sits at the column start, and the character before it is a separating space.
            Assert.NotEqual(' ', line[start]);
            Assert.True(start == 0 || line[start - 1] == ' ', $"column '{column}' is not separated");
        }

        Assert.Matches(@"^\d+$", line[..11].TrimEnd());
        Assert.Matches(@"^[\d.]+[BKMGT]$", line[11..19].TrimEnd());
    }

    [Theory]
    [InlineData(0, "0B")]
    [InlineData(1023, "1023B")]
    [InlineData(1024, "1.00K")]
    [InlineData(1536, "1.50K")]
    [InlineData(1024 * 1024 - 1, "1024.00K")]
    [InlineData(1024 * 1024, "1.00M")]
    [InlineData(1024L * 1024 * 1024, "1.00G")]
    [InlineData(1024L * 1024 * 1024 * 1024, "1.00T")]
    [InlineData(5L * 1024 * 1024 * 1024 * 1024 * 1024, "5120.00T")]
    [InlineData(-2048, "-2.00K")]
    public void Memory_is_formatted_the_way_redis_cli_formats_it(long bytes, string expected)
    {
        Assert.Equal(expected, StatRunner.BytesToHuman(bytes));
    }

    [Fact]
    public async Task Stat_and_scan_are_separate_modes_that_take_no_command()
    {
        RedireplResult both = await RedireplProcess.RunAsync(Args("--stat", "--scan"));
        Assert.Equal(2, both.ExitCode);
        Assert.Contains("separate modes", both.Stderr);

        RedireplResult withCommand = await RedireplProcess.RunAsync(Args("--stat", "PING"));
        Assert.Equal(2, withCommand.ExitCode);
        Assert.Contains("takes no command", withCommand.Stderr);
    }

    private static string[] Args(params string[] args) =>
        ["-h", RedisAvailability.Host, "-p", RedisAvailability.Port.ToString(),
         "-n", RedisAvailability.Database.ToString(), .. args];
}
