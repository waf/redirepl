using System.Text;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Runs the published binary as a subprocess and asserts exact output bytes and exit codes
/// (DESIGN.md §12).
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class EndToEndTests(RedisFixture redis)
{
    private string[] Args(params string[] args) =>
        ["-h", RedisAvailability.Host, "-p", RedisAvailability.Port.ToString(),
         "-n", RedisAvailability.Database.ToString(), .. args];

    [RedisFact]
    public async Task Raw_is_the_default_when_stdout_is_redirected()
    {
        string key = redis.Key("e2e-raw");
        await redis.ExecuteAsync("SET", key, "hello");

        RedireplResult result = await RedireplProcess.RunAsync(Args("GET", key));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello\n", result.Stdout);
    }

    [RedisFact]
    public async Task No_raw_forces_the_human_format()
    {
        string key = redis.Key("e2e-human");
        await redis.ExecuteAsync("SET", key, "hello");

        RedireplResult result = await RedireplProcess.RunAsync(Args("--no-raw", "GET", key));

        Assert.Equal("\"hello\"\n", result.Stdout);
    }

    [RedisFact]
    public async Task Delimiters_are_configurable()
    {
        string key = redis.Key("e2e-list");
        await redis.ExecuteAsync("RPUSH", key, "one", "two");

        RedireplResult result = await RedireplProcess.RunAsync(Args("-d", "|", "-D", "#", "LRANGE", key, "0", "-1"));

        Assert.Equal("one|two#", result.Stdout);
    }

    [RedisFact]
    public async Task Errors_go_to_stdout_and_exit_zero_without_dash_e()
    {
        RedireplResult result = await RedireplProcess.RunAsync(Args("NOSUCHCOMMAND"));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("unknown command", result.Stdout);
        Assert.Empty(result.Stderr);
    }

    [RedisFact]
    public async Task Dash_e_sends_the_error_to_stderr_and_exits_one()
    {
        RedireplResult result = await RedireplProcess.RunAsync(Args("-e", "NOSUCHCOMMAND"));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdoutBytes);
        Assert.Contains("unknown command", result.Stderr);
    }

    [RedisFact]
    public async Task Dash_e_exits_zero_when_the_command_succeeds()
    {
        RedireplResult result = await RedireplProcess.RunAsync(Args("-e", "PING"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("PONG\n", result.Stdout);
    }

    [RedisFact]
    public async Task Repeat_runs_the_command_n_times()
    {
        RedireplResult result = await RedireplProcess.RunAsync(Args("-r", "3", "PING"));

        Assert.Equal("PONG\nPONG\nPONG\n", result.Stdout);
    }

    [RedisFact]
    public async Task Repeat_with_an_interval_waits_between_runs()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        RedireplResult result = await RedireplProcess.RunAsync(Args("-r", "3", "-i", "0.2", "PING"));
        started.Stop();

        Assert.Equal("PONG\nPONG\nPONG\n", result.Stdout);
        Assert.True(
            started.Elapsed >= TimeSpan.FromSeconds(0.4),
            $"Expected at least 0.4s of waiting, took {started.Elapsed}.");
    }

    [RedisFact]
    public async Task Dash_x_reads_the_last_argument_from_stdin_binary_safely()
    {
        string key = redis.Key("e2e-x");
        byte[] payload = [0x00, 0x0d, 0x0a, 0xff, 0x41, 0x42];

        RedireplResult set = await RedireplProcess.RunAsync(Args("-x", "SET", key), payload);
        Assert.Equal(0, set.ExitCode);

        RedireplResult get = await RedireplProcess.RunAsync(Args("GET", key));

        // Raw mode appends the -D terminator, which defaults to a newline.
        Assert.Equal([.. payload, (byte)'\n'], get.StdoutBytes);
    }

    [RedisFact]
    public async Task Dash_capital_x_replaces_a_tagged_argument_with_stdin()
    {
        string key = redis.Key("e2e-X");

        RedireplResult set = await RedireplProcess.RunAsync(
            Args("-X", "PAYLOAD", "SET", key, "PAYLOAD"),
            "tagged-value"u8.ToArray());
        Assert.Equal(0, set.ExitCode);

        RedireplResult get = await RedireplProcess.RunAsync(Args("GET", key));

        Assert.Equal("tagged-value\n", get.Stdout);
    }

    [RedisFact]
    public async Task Dash_o_writes_the_exact_value_bytes_to_a_file()
    {
        string key = redis.Key("e2e-o");
        byte[] payload = new byte[4096];
        Random.Shared.NextBytes(payload);

        RedireplResult set = await RedireplProcess.RunAsync(Args("-x", "SET", key), payload);
        Assert.Equal(0, set.ExitCode);

        string file = Path.Combine(Path.GetTempPath(), $"redirepl-test-{Guid.NewGuid():N}.bin");
        try
        {
            // -o implies -D "", so the file holds exactly the value bytes with no terminator.
            RedireplResult get = await RedireplProcess.RunAsync(Args("-o", file, "GET", key));

            Assert.Equal(0, get.ExitCode);
            Assert.Empty(get.StdoutBytes);
            Assert.Equal(payload, await File.ReadAllBytesAsync(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [RedisFact]
    public async Task A_uri_selects_host_port_and_database()
    {
        string key = redis.Key("e2e-uri");
        await redis.ExecuteAsync("SET", key, "from-uri");

        string uri = $"redis://{RedisAvailability.Host}:{RedisAvailability.Port}/{RedisAvailability.Database}";
        RedireplResult result = await RedireplProcess.RunAsync(["-u", uri, "GET", key]);

        Assert.Equal("from-uri\n", result.Stdout);
    }

    [Fact]
    public async Task A_connection_failure_exits_with_code_three()
    {
        RedireplResult result = await RedireplProcess.RunAsync(["-p", "1", "-t", "2", "PING"]);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("Could not connect", result.Stderr);
    }

    [Fact]
    public async Task A_usage_error_exits_with_code_two()
    {
        RedireplResult result = await RedireplProcess.RunAsync(["--badopt", "PING"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--badopt", result.Stderr);
    }

    [Fact]
    public async Task Resp2_is_refused_with_a_pointer_to_redis_cli()
    {
        RedireplResult result = await RedireplProcess.RunAsync(["-2", "PING"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("redis-cli", result.Stderr);
    }

    [Fact]
    public async Task Help_lists_the_options()
    {
        RedireplResult result = await RedireplProcess.RunAsync(["--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("-p", result.Stdout);
        Assert.Contains("--show-pushes", result.Stdout);
    }

    [RedisFact]
    public async Task A_password_on_the_command_line_warns_unless_suppressed()
    {
        RedireplResult warned = await RedireplProcess.RunAsync(Args("-a", "wrong-password", "PING"));
        Assert.Contains("may not be safe", warned.Stderr);

        RedireplResult quiet = await RedireplProcess.RunAsync(Args("-a", "wrong-password", "--no-auth-warning", "PING"));
        Assert.DoesNotContain("may not be safe", quiet.Stderr);
    }

    [RedisFact]
    public async Task A_huge_value_streams_to_a_file_without_buffering_it()
    {
        const int size = 64 * 1024 * 1024;
        string key = redis.Key("e2e-huge");

        byte[] block = new byte[1024 * 1024];
        Random.Shared.NextBytes(block);
        byte[] payload = new byte[size];
        for (int offset = 0; offset < size; offset += block.Length)
        {
            block.CopyTo(payload, offset);
        }

        RedireplResult set = await RedireplProcess.RunAsync(Args("-x", "SET", key), payload);
        Assert.Equal(0, set.ExitCode);

        string file = Path.Combine(Path.GetTempPath(), $"redirepl-test-{Guid.NewGuid():N}.bin");
        try
        {
            RedireplResult get = await RedireplProcess.RunAsync(Args("-o", file, "GET", key));

            Assert.Equal(0, get.ExitCode);
            Assert.Equal(size, new FileInfo(file).Length);

            byte[] roundTripped = await File.ReadAllBytesAsync(file);
            Assert.True(payload.AsSpan().SequenceEqual(roundTripped), "The 64 MB value did not round-trip intact.");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [RedisFact]
    public async Task Utf8_arguments_and_values_survive()
    {
        string key = redis.Key("e2e-utf8");
        const string value = "héllo — wörld 🎉";

        RedireplResult set = await RedireplProcess.RunAsync(Args("SET", key, value));
        Assert.Equal(0, set.ExitCode);

        RedireplResult get = await RedireplProcess.RunAsync(Args("GET", key));

        Assert.Equal([.. Encoding.UTF8.GetBytes(value), (byte)'\n'], get.StdoutBytes);
    }
}
