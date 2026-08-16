using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Runs the same command through <c>redirepl</c> and <c>redis-cli</c> and diffs their stdout bytes
/// (DESIGN.md §12, "format parity harness"). Skipped when redis-cli is not on PATH.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class ParityTests(RedisFixture redis)
{
    [RedisCliTheory]
    // Human format.
    [InlineData("--no-raw", "HGETALL", "{hash}")]
    [InlineData("--no-raw", "SMEMBERS", "{set}")]
    [InlineData("--no-raw", "LRANGE", "{list}", "0", "-1")]
    [InlineData("--no-raw", "ZSCORE", "{zset}", "m")]
    [InlineData("--no-raw", "GET", "{str}")]
    [InlineData("--no-raw", "GET", "{binary}")]
    [InlineData("--no-raw", "GET", "{absent}")]
    [InlineData("--no-raw", "STRLEN", "{str}")]
    [InlineData("--no-raw", "HGETALL", "{absent}")]
    [InlineData("--no-raw", "SMEMBERS", "{absent}")]
    [InlineData("--no-raw", "LRANGE", "{absent}", "0", "-1")]
    [InlineData("--no-raw", "NOSUCHCOMMAND")]
    [InlineData("--no-raw", "EVAL", "return {1,{2,3},'x'}", "0")]
    [InlineData("--no-raw", "EVAL", "return {1,{2,{3,4},5},'x'}", "0")]
    [InlineData("--no-raw", "EVAL", "return {1,{},2}", "0")]
    [InlineData("--no-raw", "EVAL", "local t={} for i=1,12 do t[i]=i*100 end return t", "0")]
    [InlineData("--no-raw", "EVAL", "local t={} for i=1,10 do t[i]=i end t[11]={'a','b'} return t", "0")]
    [InlineData("--no-raw", "EVAL", "redis.setresp(3) return {map={k={1,2}}}", "0")]
    [InlineData("--no-raw", "EVAL", "redis.setresp(3) return {map={k={1}}}", "0")]
    [InlineData("--no-raw", "EVAL", "redis.setresp(3) return {map={k={{1,2}}}}", "0")]
    [InlineData("--no-raw", "EVAL", "redis.setresp(3) return {map={k={map={n='v'}}}}", "0")]
    [InlineData("--no-raw", "EVAL", "redis.setresp(3) return {map={k={map={a=1,b=2}}}}", "0")]
    [InlineData("--no-raw", "EVAL", "redis.setresp(3) return {map={k={}}}", "0")]
    [InlineData("--no-raw", "EVAL", "redis.setresp(3) return {map={a={1,2},b={3,4}}}", "0")]
    // Raw format.
    [InlineData("LRANGE", "{list}", "0", "-1")]
    [InlineData("GET", "{absent}")]
    [InlineData("GET", "{binary}")]
    [InlineData("SET", "{str}", "v")]
    [InlineData("STRLEN", "{str}")]
    [InlineData("NOSUCHCOMMAND")]
    [InlineData("HGETALL", "{hash}")]
    [InlineData("ZSCORE", "{zset}", "m")]
    [InlineData("-d", "|", "LRANGE", "{list}", "0", "-1")]
    [InlineData("-D", "#", "LRANGE", "{list}", "0", "-1")]
    [InlineData("EVAL", "return {1,{2,3},'x'}", "0")]
    // JSON and CSV. Only the cases where redis-cli's own output is well defined are listed:
    // errors, non-finite doubles, big numbers and attributes are deliberate deviations covered by
    // OutputFormatTests instead, because redis-cli emits invalid JSON or nothing at all for them.
    [InlineData("--json", "GET", "{str}")]
    [InlineData("--json", "GET", "{binary}")]
    [InlineData("--json", "GET", "{absent}")]
    [InlineData("--json", "PING")]
    [InlineData("--json", "STRLEN", "{str}")]
    [InlineData("--json", "ZSCORE", "{zset}", "m")]
    [InlineData("--json", "LRANGE", "{list}", "0", "-1")]
    [InlineData("--json", "LRANGE", "{absent}", "0", "-1")]
    [InlineData("--json", "SMEMBERS", "{set}")]
    [InlineData("--json", "HGETALL", "{hash}")]
    [InlineData("--json", "HGETALL", "{absent}")]
    [InlineData("--json", "ZRANGE", "{zset}", "0", "-1", "WITHSCORES")]
    [InlineData("--json", "EVAL", "return {1,{2,3},'x'}", "0")]
    [InlineData("--json", "EVAL", "redis.setresp(3) return {map={k={1,2}}}", "0")]
    [InlineData("--json", "EVAL", "redis.setresp(3) return {map={[1]=2}}", "0")]
    [InlineData("--quoted-json", "GET", "{str}")]
    [InlineData("--quoted-json", "GET", "{binary}")]
    [InlineData("--quoted-json", "HGETALL", "{hash}")]
    [InlineData("--csv", "GET", "{str}")]
    [InlineData("--csv", "GET", "{binary}")]
    [InlineData("--csv", "GET", "{absent}")]
    [InlineData("--csv", "PING")]
    [InlineData("--csv", "STRLEN", "{str}")]
    [InlineData("--csv", "ZSCORE", "{zset}", "m")]
    [InlineData("--csv", "LRANGE", "{list}", "0", "-1")]
    [InlineData("--csv", "LRANGE", "{absent}", "0", "-1")]
    [InlineData("--csv", "SMEMBERS", "{set}")]
    [InlineData("--csv", "HGETALL", "{hash}")]
    [InlineData("--csv", "ZRANGE", "{zset}", "0", "-1", "WITHSCORES")]
    [InlineData("--csv", "EVAL", "return {1,{2,3},'x'}", "0")]
    [InlineData("--csv", "EVAL", "redis.setresp(3) return {map={k={1,2}}}", "0")]
    [InlineData("--json", "-r", "2", "PING")]
    [InlineData("--csv", "-r", "2", "PING")]
    // Exit-code and error-stream behaviour.
    [InlineData("-e", "NOSUCHCOMMAND")]
    [InlineData("-e", "PING")]
    [InlineData("--no-raw", "-e", "NOSUCHCOMMAND")]
    [InlineData("-r", "3", "PING")]
    public async Task Redirepl_output_matches_redis_cli(params string[] args)
    {
        await SeedAsync();
        string[] resolved = [.. args.Select(Resolve)];

        RedireplResult mine = await RedireplProcess.RunAsync([.. Connection(), .. resolved]);
        RedireplResult theirs = await RedisCli.RunAsync(["-3", .. Connection(), .. resolved]);

        Assert.Equal(Describe(theirs), Describe(mine));
    }

    private static string Describe(RedireplResult result) =>
        $"exit={result.ExitCode}\nstdout={Convert.ToHexString(result.StdoutBytes)}";

    private static string[] Connection() =>
    [
        "-h", RedisAvailability.Host,
        "-p", RedisAvailability.Port.ToString(),
        "-n", RedisAvailability.Database.ToString(),
    ];

    private string Resolve(string arg) => arg switch
    {
        "{hash}" => redis.Key("p-hash"),
        "{set}" => redis.Key("p-set"),
        "{list}" => redis.Key("p-list"),
        "{zset}" => redis.Key("p-zset"),
        "{str}" => redis.Key("p-str"),
        "{binary}" => redis.Key("p-binary"),
        "{absent}" => redis.Key("p-absent"),
        _ => arg,
    };

    private async Task SeedAsync()
    {
        await redis.ExecuteAsync("DEL", redis.Key("p-hash"), redis.Key("p-set"), redis.Key("p-list"),
            redis.Key("p-zset"), redis.Key("p-str"), redis.Key("p-binary"));
        await redis.ExecuteAsync("HSET", redis.Key("p-hash"), "f1", "v1", "f2", "v2");
        await redis.ExecuteAsync("SADD", redis.Key("p-set"), "a");
        await redis.ExecuteAsync("RPUSH", redis.Key("p-list"), "one", "two");
        await redis.ExecuteAsync("ZADD", redis.Key("p-zset"), "1.5", "m");
        await redis.ExecuteAsync("SET", redis.Key("p-str"), "v");
        await redis.ExecuteAsync("SET", redis.Key("p-binary"), "a\tb\0zÿ");
    }
}
