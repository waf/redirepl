using BenchmarkDotNet.Running;
using Redirepl.Benchmarks;

// The server-backed benchmarks need a Redis to talk to, and BenchmarkDotNet runs each class in its
// own child process — so the container is started here, once, and its endpoint is forwarded to the
// children through the job's environment variables.
//
// Pass --no-server to skip Docker entirely and run only the in-memory benchmarks.
bool wantsServer = !args.Contains("--no-server", StringComparer.Ordinal);
string[] benchmarkArgs = [.. args.Where(a => a != "--no-server")];

if (wantsServer)
{
    try
    {
        Console.WriteLine("Starting the benchmark Redis container...");
        (string host, int port) = await BenchmarkRedis.StartAsync();
        Console.WriteLine($"Redis ready at {host}:{port}.");
    }
    catch (Exception ex)
    {
        // A missing Docker should not hide the in-memory numbers, but it must be loud: a silent
        // fallback would report a partial run as if it were the whole thing.
        Console.WriteLine($"WARNING: could not start Redis ({ex.GetBaseException().Message}).");
        Console.WriteLine("WARNING: the server-backed benchmarks will fail. Pass --no-server to skip them.");
    }
}

try
{
    BenchmarkSwitcher
        .FromAssembly(typeof(BenchmarkRedis).Assembly)
        .Run(benchmarkArgs, BenchmarkConfig.Create());
}
finally
{
    await BenchmarkRedis.StopAsync();
}
