using BenchmarkDotNet.Attributes;
using Redirepl.Modes;
using Redirepl.Protocol;

namespace Redirepl.Benchmarks;

/// <summary>
/// <c>--stat</c>'s per-line work: pulling six numbers plus a twenty-database keyspace total out of
/// an <c>INFO</c> reply.
/// </summary>
/// <remarks>
/// Real <c>INFO</c> text, fetched once from the container in setup rather than pasted in, so the
/// shape and size track the pinned server version. This runs once per interval — once a second by
/// default — so it is not hot; it is here because each field is found with a fresh scan of the
/// whole reply, and the benchmark makes the cost of that visible.
/// </remarks>
[MemoryDiagnoser]
public class InfoParsingBenchmarks
{
    private string _info = "";

    /// <summary>Length of the INFO text being parsed, reported so the number has a denominator.</summary>
    public int InfoLength => _info.Length;

    [GlobalSetup]
    public void Setup()
    {
        (string host, int port) = BenchmarkRedis.Endpoint();

        RespConnection connection = RespConnection.ConnectAsync(
            new ConnectionOptions { Host = host, Port = port, ConnectTimeout = 10 },
            CancellationToken.None).GetAwaiter().GetResult();

        try
        {
            RespValue reply = connection
                .ExecuteToValueAsync([CommandArg.Text("INFO")], CancellationToken.None)
                .AsTask().GetAwaiter().GetResult();

            _info = reply.Text;
        }
        finally
        {
            connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        Console.WriteLine($"INFO reply is {_info.Length:N0} characters.");
    }

    [Benchmark(Description = "One --stat line from INFO")]
    public string FormatStatLine() => StatRunner.FormatLine(_info, requests: 12345, delta: 42);
}
