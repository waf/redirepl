using Redic.Cli;
using Redic.Protocol;
using Redic.Tests.Infrastructure;

namespace Redic.Tests;

/// <summary>
/// <c>--bigkeys</c> and <c>--memkeys</c> (DESIGN.md §6).
/// </summary>
/// <remarks>
/// These modes report on an entire database, so they cannot share one with the prefix-isolated
/// tests: they run against <see cref="RedisAvailability.ScratchDatabase"/>, which is flushed first
/// and which the suite refuses to touch unless it is already empty or was named explicitly.
/// </remarks>
public sealed class BigKeysTests : IAsyncLifetime
{
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>
    /// Leaves the scratch database empty. Without this the next run finds keys there and skips
    /// itself, since the guard refuses to flush a database it was not told it owns.
    /// </summary>
    public async Task DisposeAsync()
    {
        if (RedisAvailability.ScratchSkipReason is null)
        {
            await FlushScratchAsync();
        }
    }

    [RedisScratchCliFact]
    public async Task Bigkeys_output_matches_redis_cli_line_for_line()
    {
        await SeedAsync();

        RedicResult mine = await RedicProcess.RunAsync(Args("--bigkeys"));
        RedicResult theirs = await RedisCli.RunAsync(["-3", .. Args("--bigkeys")]);

        Assert.Equal(0, mine.ExitCode);

        // Compared as a set of lines, not a byte diff, because redis-cli emits the two summary
        // blocks in the iteration order of an internal hash table: the same server with the same
        // keys gives a different order between runs. redic's order is fixed instead.
        Assert.Equal(SortedLines(theirs), SortedLines(mine));
    }

    [RedisScratchCliFact]
    public async Task Memkeys_output_matches_redis_cli_line_for_line()
    {
        await SeedAsync();

        RedicResult mine = await RedicProcess.RunAsync(Args("--memkeys"));
        RedicResult theirs = await RedisCli.RunAsync(["-3", .. Args("--memkeys")]);

        Assert.Equal(SortedLines(theirs), SortedLines(mine));

        // Every type is measured in bytes under --memkeys, whatever its natural unit is.
        Assert.DoesNotContain("items", mine.Stdout);
        Assert.DoesNotContain("members", mine.Stdout);
    }

    [RedisScratchCliFact]
    public async Task Memkeys_samples_is_passed_through_and_implies_memkeys()
    {
        await SeedAsync();

        RedicResult mine = await RedicProcess.RunAsync(Args("--memkeys-samples", "5"));
        RedicResult theirs = await RedisCli.RunAsync(["-3", .. Args("--memkeys", "--memkeys-samples", "5")]);

        Assert.Equal(SortedLines(theirs), SortedLines(mine));
    }

    [RedisScratchFact]
    public async Task Bigkeys_reports_the_biggest_key_of_each_type_in_a_fixed_order()
    {
        await SeedAsync();

        RedicResult result = await RedicProcess.RunAsync(Args("--bigkeys"));
        string[] lines = result.Stdout.Split('\n');

        Assert.Contains("Sampled 7 keys in the keyspace!", lines);

        // 5 + 5 + 5 + 7 + 5 + 5 + 6 characters of key name.
        Assert.Contains("Total key length in bytes is 38 (avg len 5.43)", lines);

        Assert.Contains("Biggest string found \"bk:s2\" has 26 bytes", lines);
        Assert.Contains("Biggest   list found \"bk:l1\" has 3 items", lines);
        Assert.Contains("Biggest    set found \"bk:set1\" has 2 members", lines);
        Assert.Contains("Biggest   hash found \"bk:h1\" has 3 fields", lines);
        Assert.Contains("Biggest   zset found \"bk:z1\" has 2 members", lines);
        Assert.Contains("Biggest stream found \"bk:st1\" has 1 entries", lines);

        Assert.Contains("2 strings with 37 bytes (28.57% of keys, avg size 18.50)", lines);
        Assert.Contains("1 hashs with 3 fields (14.29% of keys, avg size 3.00)", lines);

        // The order is fixed, unlike redis-cli's.
        string[] counts = [.. lines.Where(l => l.Contains(" of keys, avg size ")).Select(l => l.Split(' ')[1])];
        Assert.Equal(["strings", "lists", "sets", "hashs", "zsets", "streams"], counts);
    }

    [RedisScratchFact]
    public async Task An_empty_keyspace_still_reports_every_type()
    {
        await FlushScratchAsync();

        RedicResult result = await RedicProcess.RunAsync(Args("--bigkeys"));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Sampled 0 keys in the keyspace!", result.Stdout);
        Assert.Contains("Total key length in bytes is 0 (avg len 0.00)", result.Stdout);
        Assert.Contains("0 strings with 0 bytes (00.00% of keys, avg size 0.00)", result.Stdout);
    }

    [RedisScratchFact]
    public async Task A_binary_key_name_is_quoted_the_way_the_human_format_quotes_it()
    {
        await FlushScratchAsync();
        await using RespConnection connection = await ConnectAsync();

        // A 0x01 byte in the key name, built from bytes so no control character sits in this file.
        byte[] key = [(byte)'b', (byte)'i', (byte)'n', 0x01, (byte)'k', (byte)'e', (byte)'y'];
        await connection.ExecuteToValueAsync(
            [CommandArg.Text("SET"), new CommandArg(key), CommandArg.Text("v")],
            CancellationToken.None);

        RedicResult result = await RedicProcess.RunAsync(Args("--bigkeys"));

        Assert.Contains("Biggest string found \"bin\\x01key\" has 1 bytes", result.Stdout);
    }

    [Fact]
    public void Memkeys_samples_implies_memkeys_and_the_modes_are_exclusive()
    {
        var parser = new RedicCommandLine();

        Assert.True(parser.TryBind(parser.Parse(["--memkeys-samples", "5"]), out RedicOptions options, out _));
        Assert.Equal(RedicMode.MemKeys, options.Mode);
        Assert.Equal(5, options.MemkeysSamples);

        // Without the flag the SAMPLES clause is omitted entirely, leaving the server's own default.
        Assert.True(parser.TryBind(parser.Parse(["--memkeys"]), out RedicOptions plain, out _));
        Assert.Null(plain.MemkeysSamples);

        Assert.False(parser.TryBind(parser.Parse(["--bigkeys", "--memkeys"]), out _, out string conflict));
        Assert.Contains("separate modes", conflict);

        Assert.False(parser.TryBind(parser.Parse(["--memkeys-samples", "-1"]), out _, out string negative));
        Assert.Equal("--memkeys-samples value should be positive.", negative);
    }

    private static string[] SortedLines(RedicResult result) =>
        [.. result.Stdout.Split('\n').Order(StringComparer.Ordinal)];

    private static async Task SeedAsync()
    {
        await FlushScratchAsync();
        await using RespConnection connection = await ConnectAsync();

        foreach (string[] command in new[]
                 {
                     new[] { "SET", "bk:s1", "hello world" },
                     ["SET", "bk:s2", "a longer string value here"],
                     ["RPUSH", "bk:l1", "a", "b", "c"],
                     ["SADD", "bk:set1", "x", "y"],
                     ["HSET", "bk:h1", "f1", "v1", "f2", "v2", "f3", "v3"],
                     ["ZADD", "bk:z1", "1", "m1", "2", "m2"],
                     ["XADD", "bk:st1", "1-1", "f", "v"],
                 })
        {
            RespValue reply = await connection.ExecuteToValueAsync(
                [.. command.Select(CommandArg.Text)], CancellationToken.None);
            Assert.False(reply.IsError, reply.Text);
        }
    }

    private static async Task FlushScratchAsync()
    {
        await using RespConnection connection = await ConnectAsync();
        await connection.ExecuteToValueAsync([CommandArg.Text("FLUSHDB")], CancellationToken.None);
    }

    private static Task<RespConnection> ConnectAsync() => RespConnection.ConnectAsync(
        new ConnectionOptions
        {
            Host = RedisAvailability.Host,
            Port = RedisAvailability.Port,
            Database = RedisAvailability.ScratchDatabase,
            ConnectTimeout = 5,
        },
        CancellationToken.None);

    private static string[] Args(params string[] args) =>
        ["-h", RedisAvailability.Host, "-p", RedisAvailability.Port.ToString(),
         "-n", RedisAvailability.ScratchDatabase.ToString(), .. args];
}
