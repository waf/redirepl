using System.Text;
using Redirepl.Protocol;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Protocol tests against the real server (DESIGN.md §12): RESP3 handshake, the reply shapes Redis
/// actually produces, and binary safety.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class LiveProtocolTests(RedisFixture redis)
{
    [RedisFact]
    public void Handshake_negotiates_resp3()
    {
        Assert.Equal(3, redis.Connection.Hello["proto"]!.Integer);
        Assert.NotEmpty(redis.Connection.ServerVersion);
        Assert.Contains(redis.Connection.ServerName, new[] { "redis", "valkey" });
    }

    [RedisFact]
    public async Task Select_puts_us_on_the_test_database()
    {
        RespValue reply = await redis.ExecuteAsync("CLIENT", "INFO");

        Assert.Contains($"db={RedisAvailability.Database}", reply.Text);
    }

    [RedisFact]
    public async Task String_round_trip()
    {
        string key = redis.Key("str");
        await redis.ExecuteAsync("SET", key, "hello");

        RespValue value = await redis.ExecuteAsync("GET", key);

        Assert.Equal(RespType.BulkString, value.Type);
        Assert.Equal("hello", value.Text);
    }

    [RedisFact]
    public async Task Missing_key_is_a_resp3_null_not_a_legacy_null()
    {
        RespValue value = await redis.ExecuteAsync("GET", redis.Key("absent"));

        Assert.Equal(RespType.Null, value.Type);
    }

    [RedisFact]
    public async Task Hash_comes_back_as_a_resp3_map()
    {
        string key = redis.Key("hash");
        await redis.ExecuteAsync("HSET", key, "f1", "v1", "f2", "v2");

        RespValue value = await redis.ExecuteAsync("HGETALL", key);

        Assert.Equal(RespType.Map, value.Type);
        Assert.Equal("v1", value["f1"]!.Text);
        Assert.Equal("v2", value["f2"]!.Text);
    }

    [RedisFact]
    public async Task Set_comes_back_as_a_resp3_set()
    {
        string key = redis.Key("set");
        await redis.ExecuteAsync("SADD", key, "a", "b");

        RespValue value = await redis.ExecuteAsync("SMEMBERS", key);

        Assert.Equal(RespType.Set, value.Type);
        Assert.Equal(2, value.Items!.Length);
    }

    [RedisFact]
    public async Task Sorted_set_score_comes_back_as_a_resp3_double()
    {
        string key = redis.Key("zset");
        await redis.ExecuteAsync("ZADD", key, "1.5", "m");

        RespValue value = await redis.ExecuteAsync("ZSCORE", key, "m");

        Assert.Equal(RespType.Double, value.Type);
        Assert.Equal(1.5, value.AsDouble);
    }

    [RedisFact]
    public async Task Info_comes_back_as_a_verbatim_string()
    {
        RespValue value = await redis.ExecuteAsync("INFO", "server");

        Assert.Equal(RespType.VerbatimString, value.Type);
        Assert.Equal("txt", value.VerbatimEncoding);
        Assert.Contains("redis_version:", value.Text);
    }

    [RedisFact]
    public async Task Errors_are_reported_as_error_replies_not_exceptions()
    {
        RespValue value = await redis.ExecuteAsync("NOSUCHCOMMAND");

        Assert.Equal(RespType.SimpleError, value.Type);
        Assert.Contains("unknown command", value.Text);
    }

    [RedisFact]
    public async Task Every_byte_value_survives_a_round_trip()
    {
        byte[] payload = new byte[256];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)i;
        }

        string key = redis.Key("bytes");
        await redis.Connection.ExecuteToValueAsync(
            [CommandArg.Text("SET"), CommandArg.Text(key), new CommandArg(payload)],
            CancellationToken.None);

        RespValue value = await redis.ExecuteAsync("GET", key);

        Assert.Equal(payload, value.Bytes.ToArray());
    }

    [RedisFact]
    public async Task Values_containing_crlf_and_nul_survive_a_round_trip()
    {
        byte[] payload = Encoding.UTF8.GetBytes("line1\r\nline2\0tail");
        string key = redis.Key("crlf");

        await redis.Connection.ExecuteToValueAsync(
            [CommandArg.Text("SET"), CommandArg.Text(key), new CommandArg(payload)],
            CancellationToken.None);

        RespValue value = await redis.ExecuteAsync("GET", key);

        Assert.Equal(payload, value.Bytes.ToArray());
    }

    [RedisFact]
    public async Task Nested_arrays_round_trip_with_full_structure()
    {
        RespValue value = await redis.ExecuteAsync("EVAL", "return {1,{2,3},'x'}", "0");

        Assert.Equal(RespType.Array, value.Type);
        Assert.Equal(3, value.Items!.Length);
        Assert.Equal(RespType.Array, value.Items[1].Type);
        Assert.Equal(3, value.Items[1].Items![1].Integer);
    }

    [RedisFact]
    public async Task Bad_credentials_fail_the_handshake_with_a_clear_message()
    {
        // AUTH is folded into HELLO 3 (DESIGN.md §4.1), so bad credentials surface as a failed
        // handshake rather than a warning on an otherwise usable connection. An unknown username is
        // used because the stock `default` user is `nopass`, which accepts any password.
        ConnectionOptions options = RedisFixture.CreateOptions();
        options.User = "definitely-not-a-user";
        options.Password = "definitely-not-the-password";

        RedireplConnectionException error = await Assert.ThrowsAsync<RedireplConnectionException>(
            () => RespConnection.ConnectAsync(options, CancellationToken.None));

        Assert.Contains("HELLO 3 failed", error.Message);
        Assert.Contains("WRONGPASS", error.Message);
    }

    [RedisFact]
    public async Task Connecting_to_a_closed_port_reports_a_connection_failure()
    {
        ConnectionOptions options = RedisFixture.CreateOptions();
        options.Port = 1;

        RedireplConnectionException error = await Assert.ThrowsAsync<RedireplConnectionException>(
            () => RespConnection.ConnectAsync(options, CancellationToken.None));

        Assert.Contains("Could not connect", error.Message);
    }
}
