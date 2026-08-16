using Redirepl.Cli;
using Redirepl.Modes;
using Redirepl.Rendering;
using Redirepl.Repl;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// The modes that turn the connection into a one-way stream: SUBSCRIBE, MONITOR, and the blocking
/// commands that merely wait (DESIGN.md §8.3).
/// </summary>
/// <remarks>
/// These run the real binary and a real server, because the bug they guard against is structural:
/// under RESP3 a subscribe confirmation arrives as a push frame, so the ordinary request/response
/// path consumes it as out-of-band data and then waits forever for a reply the server will never
/// send. Only an end-to-end run shows that.
/// </remarks>
[Collection(RedisCollection.Name)]
public sealed class StreamingModeTests(RedisFixture redis)
{
    [Theory]
    [InlineData("SUBSCRIBE", true)]
    [InlineData("subscribe", true)]
    [InlineData("PSUBSCRIBE", true)]
    [InlineData("SSUBSCRIBE", true)]
    [InlineData("MONITOR", true)]
    [InlineData("monitor", true)]
    [InlineData("GET", false)]
    [InlineData("BLPOP", false)]
    [InlineData("UNSUBSCRIBE", false)]
    [InlineData("PUBLISH", false)]
    public void Streaming_commands_are_recognised_case_insensitively(string name, bool streaming)
    {
        Assert.Equal(streaming, StreamingMode.IsStreaming(name));
    }

    [RedisFact]
    public async Task Subscribe_prints_the_confirmation_and_then_every_message()
    {
        string channel = redis.Key("chan");
        using RedireplStream subscriber = RedireplProcess.Start(Args("SUBSCRIBE", channel));

        // The confirmation is a RESP3 push frame; raw output flattens it to one element per line.
        Assert.Equal(["subscribe", channel, "1"], await subscriber.ReadLinesAsync(3));

        await PublishUntilDeliveredAsync(channel, "first");
        Assert.Equal(["message", channel, "first"], await subscriber.ReadLinesAsync(3));

        await redis.ExecuteAsync("PUBLISH", channel, "second");
        Assert.Equal(["message", channel, "second"], await subscriber.ReadLinesAsync(3));
    }

    [RedisFact]
    public async Task Psubscribe_reports_the_pattern_alongside_the_channel()
    {
        string pattern = redis.Key("news.*");
        string channel = redis.Key("news.sport");
        using RedireplStream subscriber = RedireplProcess.Start(Args("PSUBSCRIBE", pattern));

        Assert.Equal(["psubscribe", pattern, "1"], await subscriber.ReadLinesAsync(3));

        await PublishUntilDeliveredAsync(channel, "goal");
        Assert.Equal(["pmessage", pattern, channel, "goal"], await subscriber.ReadLinesAsync(4));
    }

    [RedisFact]
    public async Task Subscribe_renders_through_the_selected_output_format()
    {
        string channel = redis.Key("chan-json");
        using RedireplStream subscriber = RedireplProcess.Start(Args("--json", "SUBSCRIBE", channel));

        Assert.Equal($"[\"subscribe\",\"{channel}\",1]", await subscriber.ReadLineAsync());

        await PublishUntilDeliveredAsync(channel, "hi");
        Assert.Equal($"[\"message\",\"{channel}\",\"hi\"]", await subscriber.ReadLineAsync());
    }

    [RedisFact]
    public async Task Monitor_streams_the_commands_other_clients_run()
    {
        using RedireplStream monitor = RedireplProcess.Start(Args("MONITOR"));

        Assert.Equal("OK", await monitor.ReadLineAsync());

        string key = redis.Key("monitored");
        await redis.ExecuteAsync("SET", key, "v");

        // Other tests share the server, so skip past whatever else it is echoing.
        string? seen = await ReadUntilAsync(monitor, line => line.Contains(key, StringComparison.Ordinal));

        Assert.NotNull(seen);
        Assert.Contains("\"SET\"", seen);
        Assert.Contains($"[{RedisAvailability.Database} ", seen);
    }

    [RedisFact]
    public async Task A_blocking_command_waits_for_its_one_reply_and_needs_no_special_mode()
    {
        string key = redis.Key("blocking");
        using RedireplStream client = RedireplProcess.Start(Args("BLPOP", key, "10"));

        // Nothing is printed until the push arrives — which is the whole point of the command.
        await Task.Delay(200);
        await redis.ExecuteAsync("RPUSH", key, "value");

        Assert.Equal([key, "value"], await client.ReadLinesAsync(2));
    }

    [RedisFact]
    public async Task In_the_repl_subscribe_streams_until_ctrl_c_returns_to_the_prompt()
    {
        var buffer = new SharedBuffer();
        var sink = new OutputSink(buffer);
        await using var session = new ReplSession(Options(), sink, colors: false);
        string channel = redis.Key("repl-chan");

        using var interrupt = new CancellationTokenSource();
        Task<bool> streaming = session.ExecuteLineAsync($"SUBSCRIBE {channel}", interrupt.Token);

        await buffer.WaitForAsync("Reading messages... (press Ctrl-C to quit)");
        await buffer.WaitForAsync("1) \"subscribe\"");

        await PublishUntilDeliveredAsync(channel, "from the repl");
        await buffer.WaitForAsync("3) \"from the repl\"");

        await interrupt.CancelAsync();

        // Ctrl+C ends the mode, not the session: ExecuteLineAsync returns "keep going".
        Assert.True(await streaming.WaitAsync(TimeSpan.FromSeconds(10)));

        // A half-read frame cannot be resumed, so the connection is dropped and re-established
        // lazily — the same policy as an interrupted ordinary command (DESIGN.md §8.3).
        Assert.False(session.IsConnected);
        Assert.True(await session.ExecuteLineAsync("PING", CancellationToken.None));
        sink.Flush();
        Assert.Contains("PONG", buffer.Text);
    }

    [RedisFact]
    public async Task The_repl_prints_pushes_that_arrived_while_the_prompt_was_idle()
    {
        var buffer = new SharedBuffer();
        var sink = new OutputSink(buffer);
        await using var session = new ReplSession(Options(), sink, colors: false);
        string key = redis.Key("tracked");
        await redis.ExecuteAsync("SET", key, "before");

        // Client-side caching is the reliable way to make the server push something to an
        // otherwise idle connection.
        await session.ExecuteLineAsync("CLIENT TRACKING ON", CancellationToken.None);
        await session.ExecuteLineAsync($"GET {key}", CancellationToken.None);

        await redis.ExecuteAsync("SET", key, "after");

        // The drain is deliberately non-blocking, so poll it the way the prompt loop does.
        for (int attempt = 0; attempt < 100 && !buffer.Text.Contains("invalidate", StringComparison.Ordinal); attempt++)
        {
            await session.FlushPendingPushesAsync(CancellationToken.None);
            await Task.Delay(50);
        }

        sink.Flush();
        Assert.Contains("(push) 1) \"invalidate\"", buffer.Text);
        Assert.Contains(key, buffer.Text);
    }

    private static RedireplOptions Options() => new()
    {
        Connection =
        {
            Host = RedisAvailability.Host,
            Port = RedisAvailability.Port,
            Database = RedisAvailability.Database,
            ConnectTimeout = 5,
        },
    };

    private static async Task<string?> ReadUntilAsync(RedireplStream stream, Func<string, bool> predicate)
    {
        for (int i = 0; i < 50; i++)
        {
            string line = await stream.ReadLineAsync(TimeSpan.FromSeconds(2));
            if (predicate(line))
            {
                return line;
            }
        }

        return null;
    }

    /// <summary>
    /// Publishes until at least one subscriber is registered, so the test does not race the
    /// subscriber's connect-and-subscribe.
    /// </summary>
    private async Task PublishUntilDeliveredAsync(string channel, string message)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if ((await redis.ExecuteAsync("PUBLISH", channel, message)).Integer > 0)
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"No subscriber registered for {channel} within 10s.");
    }

    private static string[] Args(params string[] args) =>
        ["-h", RedisAvailability.Host, "-p", RedisAvailability.Port.ToString(),
         "-n", RedisAvailability.Database.ToString(), .. args];
}
