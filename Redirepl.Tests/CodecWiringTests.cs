using System.IO.Compression;
using System.Text;
using Redirepl.Cli;
using Redirepl.Codecs;
using Redirepl.Rendering;
using Redirepl.Repl;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// <c>--decode</c>/<c>--encode</c> and the REPL's <c>| chain</c> / <c>&gt; file</c> / <c>:decode</c>
/// (DESIGN.md §9.2, §9.3, §9.4).
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class CodecWiringTests(RedisFixture redis)
{
    private const string Json = "{\"user\":\"will\",\"tags\":[1,2],\"emoji\":\"party \U0001F389\"}";

    private static byte[] Gzip(byte[] payload)
    {
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(payload);
        }

        return output.ToArray();
    }

    private string[] Args(params string[] args) =>
        ["-h", RedisAvailability.Host, "-p", RedisAvailability.Port.ToString(),
         "-n", RedisAvailability.Database.ToString(), .. args];

    // ---- one-shot --decode ----

    [RedisFact]
    public async Task Decode_auto_sniffs_compression_and_pretty_prints_json()
    {
        string key = redis.Key("dec-auto");
        await RedireplProcess.RunAsync(Args("-x", "SET", key), Gzip(Encoding.UTF8.GetBytes(Json)));

        RedireplResult result = await RedireplProcess.RunAsync(Args("--no-raw", "--decode", "auto", "GET", key));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            "{\n  \"user\": \"will\",\n  \"tags\": [\n    1,\n    2\n  ],\n  \"emoji\": \"party \U0001F389\"\n}\n",
            result.Stdout.ReplaceLineEndings("\n"));
    }

    [RedisFact]
    public async Task An_explicit_chain_decodes_the_same_way()
    {
        string key = redis.Key("dec-explicit");
        await RedireplProcess.RunAsync(Args("-x", "SET", key), Gzip(Encoding.UTF8.GetBytes(Json)));

        RedireplResult result = await RedireplProcess.RunAsync(Args("--no-raw", "--decode", "gzip,json", "GET", key));

        Assert.Contains("\"user\": \"will\"", result.Stdout);
    }

    [RedisFact]
    public async Task A_wrong_chain_reports_on_stderr_shows_the_previous_stage_and_still_exits_zero()
    {
        string key = redis.Key("dec-wrong");
        await redis.ExecuteAsync("SET", key, "plain text");

        RedireplResult result = await RedireplProcess.RunAsync(Args("--no-raw", "--decode", "zstd,json", "GET", key));

        // A decode failure is a display concern, not a command failure (DESIGN.md §9.1).
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("\"plain text\"\n", result.Stdout);
        Assert.Contains("decode error at stage 'zstd'", result.Stderr);
        Assert.Contains("showing output of previous stage", result.Stderr);
    }

    [RedisFact]
    public async Task Decoding_applies_to_aggregate_elements_but_not_to_map_keys()
    {
        string key = redis.Key("dec-hash");
        byte[] compressed = Gzip("{\"a\":1}"u8.ToArray());

        await redis.ExecuteAsync("DEL", key);
        await RedireplProcess.RunAsync(Args("-X", "PAYLOAD", "HSET", key, "field", "PAYLOAD"), compressed);

        RedireplResult result = await RedireplProcess.RunAsync(Args("--no-raw", "--decode", "auto", "HGETALL", key));

        // The key stays a plain quoted string; only the value is decoded.
        Assert.Contains("1# \"field\" =>", result.Stdout);
        Assert.Contains("\"a\": 1", result.Stdout);
    }

    [RedisFact]
    public async Task Decode_auto_falls_back_to_hex_for_binary_values()
    {
        string key = redis.Key("dec-binary");
        await RedireplProcess.RunAsync(Args("-x", "SET", key), [0x00, 0x01, 0xfe, 0xff]);

        RedireplResult result = await RedireplProcess.RunAsync(Args("--no-raw", "--decode", "auto", "GET", key));

        Assert.Equal("0001feff\n", result.Stdout);
    }

    [Fact]
    public async Task An_unparseable_chain_is_a_usage_error()
    {
        RedireplResult result = await RedireplProcess.RunAsync(["--decode", "nonsense", "GET", "k"]);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Contains("Unknown codec 'nonsense'", result.Stderr);
    }

    [RedisFact]
    public async Task A_value_too_large_to_buffer_is_decoded_as_it_streams()
    {
        // Above RespReader's 1 MiB threshold, so the reply body arrives as a bounded PipeReader
        // and the chain has to compose over it rather than over a buffer (DESIGN.md §9.1).
        string key = redis.Key("dec-stream");
        byte[] original = Encoding.UTF8.GetBytes(new string('x', 4 * 1024 * 1024));

        RedireplResult set = await RedireplProcess.RunAsync(Args("-x", "SET", key), Gzip(original));
        Assert.Equal(0, set.ExitCode);

        // A transform-only chain takes the streaming path; utf8 keeps it unquoted.
        RedireplResult result = await RedireplProcess.RunAsync(Args("--decode", "gzip,utf8", "-D", "", "GET", key));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(original.Length, result.StdoutBytes.Length);
        Assert.True(original.AsSpan().SequenceEqual(result.StdoutBytes), "The streamed value did not round-trip.");
    }

    [RedisFact]
    public async Task A_streamed_value_can_also_be_decoded_and_redirected_to_a_file()
    {
        string key = redis.Key("dec-stream-file");
        byte[] original = new byte[2 * 1024 * 1024];
        Random.Shared.NextBytes(original);

        await RedireplProcess.RunAsync(Args("-x", "SET", key), Gzip(original));

        string file = Path.Combine(Path.GetTempPath(), $"redirepl-stream-{Guid.NewGuid():N}.bin");
        try
        {
            RedireplResult result = await RedireplProcess.RunAsync(Args("--decode", "gzip", "-o", file, "GET", key));

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(original, await File.ReadAllBytesAsync(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    // ---- one-shot --encode ----

    [RedisFact]
    public async Task Encode_gzip_round_trips_through_decode_auto()
    {
        string key = redis.Key("enc-gzip");

        RedireplResult set = await RedireplProcess.RunAsync(
            Args("--encode", "gzip", "-x", "SET", key), Encoding.UTF8.GetBytes(Json));
        Assert.Equal(0, set.ExitCode);

        // Stored compressed...
        RedireplResult stored = await RedireplProcess.RunAsync(Args("GET", key));
        Assert.Equal(0x1f, stored.StdoutBytes[0]);
        Assert.Equal(0x8b, stored.StdoutBytes[1]);

        // ...and readable again.
        RedireplResult decoded = await RedireplProcess.RunAsync(Args("--no-raw", "--decode", "auto", "GET", key));
        Assert.Contains("\"user\": \"will\"", decoded.Stdout);
    }

    [RedisFact]
    public async Task Encode_json_validates_and_minifies()
    {
        string key = redis.Key("enc-json");

        RedireplResult set = await RedireplProcess.RunAsync(
            Args("--encode", "json", "-x", "SET", key),
            Encoding.UTF8.GetBytes("{ \"a\" : [ 1, 2 ] }"));
        Assert.Equal(0, set.ExitCode);

        RedireplResult stored = await RedireplProcess.RunAsync(Args("GET", key));
        Assert.Equal("{\"a\":[1,2]}\n", stored.Stdout);
    }

    [RedisFact]
    public async Task Encode_json_refuses_invalid_input_rather_than_storing_it()
    {
        string key = redis.Key("enc-bad");

        RedireplResult result = await RedireplProcess.RunAsync(
            Args("--encode", "json", "-x", "SET", key), "not json"u8.ToArray());

        Assert.Equal(ExitCodes.Error, result.ExitCode);
        Assert.Contains("not valid JSON", result.Stderr);
        Assert.DoesNotContain("Unhandled exception", result.Stderr);

        // Nothing was stored.
        Assert.Equal(Redirepl.Protocol.RespType.Null, (await redis.ExecuteAsync("GET", key)).Type);
    }

    [RedisFact]
    public async Task Encode_chains_apply_left_to_right()
    {
        string key = redis.Key("enc-chain");

        RedireplResult set = await RedireplProcess.RunAsync(
            Args("--encode", "json,gzip", "-x", "SET", key),
            Encoding.UTF8.GetBytes("{ \"a\" : 1 }"));
        Assert.Equal(0, set.ExitCode);

        RedireplResult decoded = await RedireplProcess.RunAsync(Args("--decode", "gzip", "GET", key));
        Assert.Equal("{\"a\":1}\n", decoded.Stdout);
    }

    [Fact]
    public void Encode_chains_reject_names_that_only_make_sense_when_decoding()
    {
        Assert.False(CodecEncoder.TryParseChain("auto", out _, out string error));
        Assert.Contains("no meaning when encoding", error);

        Assert.False(CodecEncoder.TryParseChain("utf8", out _, out error));
        Assert.Contains("no meaning when encoding", error);

        Assert.True(CodecEncoder.TryParseChain("json,gzip", out IReadOnlyList<string> steps, out _));
        Assert.Equal(["json", "gzip"], steps);
    }

    // ---- REPL suffixes ----

    [Theory]
    [InlineData("GET k | json", "GET k", "json")]
    [InlineData("GET k | gzip,json", "GET k", "gzip,json")]
    [InlineData("5 GET k | json", "GET k", "json")]
    [InlineData("GET k | auto", "GET k", "auto")]
    public void A_trailing_pipe_sets_a_per_command_decode_chain(string line, string command, string spec)
    {
        ParsedCommand parsed = InputParser.Parse(line);

        Assert.Equal(command.Split(' '), parsed.Arguments.Select(a => a.Text));
        Assert.NotNull(parsed.Decode);
        Assert.Equal(spec, parsed.Decode!.Spec);
    }

    [Theory]
    // Not a codec chain, so it stays an ordinary argument.
    [InlineData("LPUSH l | somekey")]
    [InlineData("SET k \"|\" json")]
    // A quoted pipe is never a suffix.
    [InlineData("SET k \"|\"")]
    public void A_pipe_that_is_not_a_codec_chain_stays_an_argument(string line)
    {
        ParsedCommand parsed = InputParser.Parse(line);

        Assert.Null(parsed.Decode);
    }

    [Fact]
    public void A_trailing_redirect_sets_the_output_file()
    {
        ParsedCommand parsed = InputParser.Parse("GET big > dump.bin");

        Assert.Equal(["GET", "big"], parsed.Arguments.Select(a => a.Text));
        Assert.Equal("dump.bin", parsed.OutputFile);
        Assert.Null(parsed.Decode);
    }

    [Fact]
    public void A_chain_and_a_redirect_compose()
    {
        ParsedCommand parsed = InputParser.Parse("GET big | zstd > value.json");

        Assert.Equal(["GET", "big"], parsed.Arguments.Select(a => a.Text));
        Assert.Equal("value.json", parsed.OutputFile);
        Assert.Equal("zstd", parsed.Decode!.Spec);
    }

    [Fact]
    public void A_quoted_redirect_stays_an_argument()
    {
        ParsedCommand parsed = InputParser.Parse("SET k \">\"");

        Assert.Null(parsed.OutputFile);
        Assert.Equal(["SET", "k", ">"], parsed.Arguments.Select(a => a.Text));
    }

    [RedisFact]
    public async Task The_repl_decodes_with_a_per_command_chain()
    {
        string key = redis.Key("repl-pipe");
        await RedireplProcess.RunAsync(Args("-x", "SET", key), Gzip(Encoding.UTF8.GetBytes(Json)));

        (string output, ReplSession session) = await RunReplAsync($"GET {key} | gzip,json");
        await session.DisposeAsync();

        Assert.Contains("\"user\": \"will\"", output);
    }

    [RedisFact]
    public async Task The_repl_session_default_is_set_with_decode_and_cleared_with_off()
    {
        string key = redis.Key("repl-decode");
        await RedireplProcess.RunAsync(Args("-x", "SET", key), Gzip(Encoding.UTF8.GetBytes(Json)));

        (string output, ReplSession session) = await RunReplAsync(
            ":decode auto",
            $"GET {key}",
            ":decode off",
            $"GET {key}");
        await session.DisposeAsync();

        Assert.Contains("decode auto", output);
        Assert.Contains("\"user\": \"will\"", output);
        Assert.Contains("decode off", output);

        // After :decode off the raw compressed bytes come back, escaped.
        Assert.Contains("\\x1f\\x8b", output);
    }

    [RedisFact]
    public async Task The_repl_rejects_an_unknown_chain_without_running_the_command()
    {
        (string output, ReplSession session) = await RunReplAsync(":decode nonsense");
        await session.DisposeAsync();

        Assert.Contains("Unknown codec 'nonsense'", output);
    }

    [RedisFact]
    public async Task The_repl_writes_a_value_to_a_file_with_a_redirect()
    {
        string key = redis.Key("repl-redirect");
        byte[] payload = new byte[4096];
        Random.Shared.NextBytes(payload);
        await RedireplProcess.RunAsync(Args("-x", "SET", key), payload);

        string file = Path.Combine(Path.GetTempPath(), $"redirepl-repl-{Guid.NewGuid():N}.bin");
        try
        {
            (string output, ReplSession session) = await RunReplAsync($"GET {key} > {file}");
            await session.DisposeAsync();

            Assert.Contains("wrote 4,096 bytes", output);
            Assert.Equal(payload, await File.ReadAllBytesAsync(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static async Task<(string Output, ReplSession Session)> RunReplAsync(params string[] lines)
    {
        var buffer = new MemoryStream();
        var sink = new OutputSink(buffer);
        var session = new ReplSession(
            new RedireplOptions
            {
                Connection =
                {
                    Host = RedisAvailability.Host,
                    Port = RedisAvailability.Port,
                    Database = RedisAvailability.Database,
                    ConnectTimeout = 5,
                },
            },
            sink,
            colors: false);

        foreach (string line in lines)
        {
            await session.ExecuteLineAsync(line, CancellationToken.None);
        }

        sink.Flush();
        return (Encoding.UTF8.GetString(buffer.ToArray()), session);
    }
}
