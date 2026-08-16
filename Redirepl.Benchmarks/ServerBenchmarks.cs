using System.Text;
using BenchmarkDotNet.Attributes;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Benchmarks;

/// <summary>
/// Full round trips against a real server: send a command, read the reply, render it.
/// </summary>
/// <remarks>
/// <para>
/// These are dominated by the loopback round trip, so they are not where a rendering optimisation
/// will show up — <see cref="RenderingBenchmarks"/> is. What they are good for is the opposite
/// question: how much of a command's cost is redirepl's at all. If <c>PING</c> and a 1000-element
/// <c>LRANGE</c> cost nearly the same, the answer is "almost none of it", and that is worth knowing
/// before optimising anything on this path.
/// </para>
/// <para>
/// One connection for the whole class, opened in setup, because reconnecting per iteration would
/// measure the handshake instead.
/// </para>
/// </remarks>
[MemoryDiagnoser]
public class ServerBenchmarks
{
    private const string KeyPrefix = "bench:";
    private const int ListLength = 1_000;
    private const int HashFields = 500;
    private const int LargeValueBytes = 256 * 1024;

    /// <summary>
    /// Past <see cref="RespReader.DefaultStreamThreshold"/>, so this is the whole streaming path
    /// end to end over a real socket — the shape DESIGN.md §10's "500 MB GET to a file grows the
    /// heap by less than 16 MB" target is about. Watch the Allocated column, not the time.
    /// </summary>
    private const int StreamedValueBytes = 48 * 1024 * 1024;

    private readonly OutputSink _sink = new(Stream.Null);
    private RespConnection _connection = null!;
    private IRespVisitor _renderer = null!;

    [GlobalSetup]
    public void Setup()
    {
        (string host, int port) = BenchmarkRedis.Endpoint();

        _connection = RespConnection.ConnectAsync(
            new ConnectionOptions { Host = host, Port = port, ConnectTimeout = 10 },
            CancellationToken.None).GetAwaiter().GetResult();

        _renderer = ReplyRenderer.Create(
            OutputFormat.Raw, _sink, colors: false, "\n"u8.ToArray(), "\n"u8.ToArray());

        Seed().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true, Description = "PING (round-trip floor)")]
    public ValueTask<RespType> Ping() => Execute("PING");

    [Benchmark(Description = "GET, 13-byte value")]
    public ValueTask<RespType> GetSmall() => Execute("GET", KeyPrefix + "small");

    [Benchmark(Description = "GET, 256 KiB value")]
    public ValueTask<RespType> GetLarge() => Execute("GET", KeyPrefix + "large");

    [Benchmark(Description = "GET, 48 MiB value (streamed)")]
    public ValueTask<RespType> GetStreamed() => Execute("GET", KeyPrefix + "streamed");

    [Benchmark(Description = "LRANGE, 1000 elements")]
    public ValueTask<RespType> LRange() => Execute("LRANGE", KeyPrefix + "list", "0", "-1");

    [Benchmark(Description = "HGETALL, 500 fields (RESP3 map)")]
    public ValueTask<RespType> HGetAll() => Execute("HGETALL", KeyPrefix + "hash");

    [GlobalCleanup]
    public void Cleanup()
    {
        _connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _sink.Dispose();
    }

    private ValueTask<RespType> Execute(params string[] words)
    {
        var args = new CommandArg[words.Length];
        for (int i = 0; i < words.Length; i++)
        {
            args[i] = CommandArg.Text(words[i]);
        }

        return _connection.ExecuteAsync(args, _renderer, CancellationToken.None);
    }

    private async Task Seed()
    {
        await Run("SET", KeyPrefix + "small", "hello, world");
        await Run("SET", KeyPrefix + "large", new string('x', LargeValueBytes));
        await Run("SET", KeyPrefix + "streamed", new string('x', StreamedValueBytes));
        await Run("DEL", KeyPrefix + "list");
        await Run("DEL", KeyPrefix + "hash");

        var list = new List<CommandArg> { CommandArg.Text("RPUSH"), CommandArg.Text(KeyPrefix + "list") };
        for (int i = 0; i < ListLength; i++)
        {
            list.Add(CommandArg.Text($"member:{i:D6}"));
        }

        await _connection.ExecuteToValueAsync(list, CancellationToken.None);

        var hash = new List<CommandArg> { CommandArg.Text("HSET"), CommandArg.Text(KeyPrefix + "hash") };
        for (int i = 0; i < HashFields; i++)
        {
            hash.Add(CommandArg.Text($"field:{i:D5}"));
            hash.Add(CommandArg.Text($"value-{i:D5}-with some text"));
        }

        await _connection.ExecuteToValueAsync(hash, CancellationToken.None);
    }

    private async Task Run(params string[] words)
    {
        var args = new CommandArg[words.Length];
        for (int i = 0; i < words.Length; i++)
        {
            args[i] = new CommandArg(Encoding.UTF8.GetBytes(words[i]));
        }

        RespValue reply = await _connection.ExecuteToValueAsync(args, CancellationToken.None);
        if (reply.IsError)
        {
            throw new InvalidOperationException($"Seeding failed at {words[0]}: {reply.Text}");
        }
    }
}
