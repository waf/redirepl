using System.Text;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// <c>--scan</c> and the stdin batch mode (DESIGN.md §6), both run through the real binary.
/// </summary>
/// <remarks>
/// Scan output is compared as a set rather than byte-for-byte against redis-cli: <c>SCAN</c> makes
/// no ordering guarantee, so a byte diff between two runs would be flaky by construction. The
/// batch-mode expectations were diffed against redis-cli 8.10.0 by hand and are byte-identical.
/// </remarks>
[Collection(RedisCollection.Name)]
public sealed class ScanAndBatchTests(RedisFixture redis)
{
    [RedisFact]
    public async Task Scan_lists_every_matching_key_and_nothing_else()
    {
        string[] keys = [.. Enumerable.Range(0, 5).Select(i => redis.Key($"listed-{i}"))];
        foreach (string key in keys)
        {
            await redis.ExecuteAsync("SET", key, "v");
        }

        await redis.ExecuteAsync("SET", redis.Key("unlisted-1"), "v");

        RedireplResult result = await RedireplProcess.RunAsync(Args("--scan", "--pattern", redis.Key("listed-*")));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([.. keys.Order()], [.. Lines(result).Order()]);
    }

    [RedisFact]
    public async Task Scan_walks_the_whole_cursor_even_with_a_small_count()
    {
        string[] keys = [.. Enumerable.Range(0, 60).Select(i => redis.Key($"page-{i:00}"))];
        foreach (string key in keys)
        {
            await redis.ExecuteAsync("SET", key, "v");
        }

        // COUNT 3 guarantees many round trips, so a cursor loop that stopped after the first
        // batch — or looped forever — would show up here.
        RedireplResult result = await RedireplProcess.RunAsync(
            Args("--scan", "--pattern", redis.Key("page-*"), "--count", "3"));

        Assert.Equal([.. keys.Order()], [.. Lines(result).Distinct().Order()]);
    }

    [RedisFact]
    public async Task Scan_quotes_keys_in_the_human_format()
    {
        string key = redis.Key("scan-quoted");
        await redis.ExecuteAsync("SET", key, "v");

        RedireplResult result = await RedireplProcess.RunAsync(Args("--scan", "--pattern", key, "--no-raw"));

        Assert.Equal($"\"{key}\"\n", result.Stdout);
    }

    [RedisFact]
    public async Task A_quoted_pattern_can_name_bytes_a_plain_pattern_cannot()
    {
        string key = redis.Key("scan-bin\u0001x");
        await redis.ExecuteAsync("SET", key, "v");

        RedireplResult result = await RedireplProcess.RunAsync(
            Args("--scan", "--quoted-pattern", $"\"{redis.Key("scan-bin")}\\x01*\""));

        Assert.Equal([key], Lines(result));
    }

    [RedisFact]
    public async Task Scan_reports_an_empty_keyspace_as_no_output_at_all()
    {
        RedireplResult result = await RedireplProcess.RunAsync(Args("--scan", "--pattern", redis.Key("nothing-*")));

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Stdout);
    }

    [RedisFact]
    public async Task Commands_are_read_from_stdin_one_per_line()
    {
        string key = redis.Key("batch");

        RedireplResult result = await Script($"PING\nSET {key} v1\nGET {key}\n");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("PONG\nOK\nv1\n", result.Stdout);
    }

    [RedisFact]
    public async Task A_script_keeps_going_after_an_error_and_still_exits_zero()
    {
        string key = redis.Key("batch-error");
        await redis.ExecuteAsync("SET", key, "v");

        // Matching redis-cli: errors go to stdout, -e does not apply here, and the exit code
        // stays 0 — the flag governs the one-shot path, where one command's outcome is the
        // program's outcome.
        RedireplResult result = await Script($"LPUSH {key} x\nPING\n", "-e");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("WRONGTYPE Operation against a key holding the wrong kind of value\n\nPONG\n", result.Stdout);
        Assert.Empty(result.Stderr);
    }

    [RedisFact]
    public async Task A_script_honours_quoting_the_repeat_prefix_and_blank_lines()
    {
        string key = redis.Key("batch-counter");

        RedireplResult result = await Script($"ECHO \"a b\"\n\n3 INCR {key}\n");

        Assert.Equal("a b\n1\n2\n3\n", result.Stdout);
    }

    [RedisFact]
    public async Task A_malformed_line_is_reported_and_the_script_continues()
    {
        RedireplResult result = await Script("ECHO \"unbalanced\nPING\n");

        Assert.Equal("Invalid argument(s)\nPONG\n", result.Stdout);
    }

    [RedisFact]
    public async Task Quit_ends_the_script_early()
    {
        RedireplResult result = await Script("PING\nQUIT\nECHO never\n");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("PONG\n", result.Stdout);
    }

    [RedisFact]
    public async Task A_script_can_select_a_format_and_use_codec_suffixes()
    {
        string key = redis.Key("batch-json");
        await redis.ExecuteAsync("SET", key, "{\"a\":1}");

        RedireplResult formatted = await Script($"HGETALL {redis.Key("batch-absent")}\nGET {key}\n", "--json");
        Assert.Equal($"{{}}\n\"{{\\\"a\\\":1}}\"\n", formatted.Stdout);

        // The per-command suffixes the REPL understands work in a script too.
        RedireplResult decoded = await Script($"GET {key} | json\n");
        Assert.Equal("{\n  \"a\": 1\n}\n", decoded.Stdout);
    }

    private Task<RedireplResult> Script(string commands, params string[] flags) =>
        RedireplProcess.RunAsync(Args(flags), Encoding.UTF8.GetBytes(commands));

    private static string[] Lines(RedireplResult result) =>
        result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string[] Args(params string[] args) =>
        ["-h", RedisAvailability.Host, "-p", RedisAvailability.Port.ToString(),
         "-n", RedisAvailability.Database.ToString(), .. args];
}
