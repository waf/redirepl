using Testcontainers.Redis;

namespace Redirepl.Benchmarks;

/// <summary>
/// The server the benchmarks measure against: one Testcontainers Redis for the whole run.
/// </summary>
/// <remarks>
/// <para>
/// BenchmarkDotNet runs each benchmark class in its own child process, so the container is started
/// once here in the host and its mapped endpoint is published as environment variables, which the
/// children inherit. Starting one per child would add seconds of container startup to every
/// measured class without measuring anything different.
/// </para>
/// <para>
/// Publishing through the process environment rather than through the BenchmarkDotNet job is
/// deliberate: a <c>--job short</c> on the command line replaces the configured job, and the
/// endpoint has to survive that.
/// </para>
/// <para>
/// Same pinned image as the test suite, for the same reason: a different server version moves the
/// numbers for reasons that have nothing to do with redirepl.
/// </para>
/// </remarks>
internal static class BenchmarkRedis
{
    public const string HostVariable = "REDIREPL_BENCH_HOST";
    public const string PortVariable = "REDIREPL_BENCH_PORT";

    /// <summary>Matches Redirepl.Tests' RedisAvailability.Image.</summary>
    private const string Image = "redis:8.10.0";

    private static RedisContainer? _container;

    /// <summary>Starts the container and publishes its endpoint to this process's environment.</summary>
    public static async Task<(string Host, int Port)> StartAsync()
    {
        _container = new RedisBuilder(Image).Build();
        await _container.StartAsync().ConfigureAwait(false);

        string host = _container.Hostname;
        int port = _container.GetMappedPublicPort(RedisBuilder.RedisPort);

        Environment.SetEnvironmentVariable(HostVariable, host);
        Environment.SetEnvironmentVariable(
            PortVariable, port.ToString(System.Globalization.CultureInfo.InvariantCulture));

        return (host, port);
    }

    public static async Task StopAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
            _container = null;
        }
    }

    /// <summary>The endpoint the host process published, read from a benchmark child process.</summary>
    public static (string Host, int Port) Endpoint()
    {
        string? host = Environment.GetEnvironmentVariable(HostVariable);
        string? port = Environment.GetEnvironmentVariable(PortVariable);

        if (host is null || !int.TryParse(port, out int parsed))
        {
            throw new InvalidOperationException(
                $"{HostVariable}/{PortVariable} are not set. The server benchmarks expect " +
                "Redirepl.Benchmarks' own entry point to have started the container first. Set " +
                "them by hand to point at an existing server, or pass --no-server to skip these.");
        }

        return (host, parsed);
    }
}
