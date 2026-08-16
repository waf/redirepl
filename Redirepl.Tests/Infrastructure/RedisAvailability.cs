using Testcontainers.Redis;

namespace Redirepl.Tests.Infrastructure;

/// <summary>
/// The integration-test server: one Redis container started for the whole test run (DESIGN.md §12).
/// Tests are skipped with a clear message rather than failing when Docker is not usable.
/// </summary>
public static class RedisAvailability
{
    /// <summary>
    /// Pinned, because the suite compares byte-for-byte against redis-cli 8.10.0 and a different
    /// server version would move the goalposts in ways only some of the assertions would catch.
    /// </summary>
    public const string Image = "redis:8.10.0";

    /// <summary>Database used by the prefix-isolated tests.</summary>
    public const int Database = 15;

    /// <summary>
    /// A database the tests may <c>FLUSHDB</c>. The keyspace-wide modes (<c>--bigkeys</c>,
    /// <c>--memkeys</c>) report on a whole database, so they cannot share one with the
    /// prefix-isolated tests.
    /// </summary>
    public const int ScratchDatabase = 14;

    private static readonly Lazy<(RedisContainer? Container, string? SkipReason)> Server =
        new(Start, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string Host => Instance.Hostname;

    public static int Port => Instance.GetMappedPublicPort(RedisBuilder.RedisPort);

    /// <summary>Null when the server is usable, otherwise the reason to skip.</summary>
    public static string? SkipReason => Server.Value.SkipReason;

    private static RedisContainer Instance =>
        Server.Value.Container ?? throw new InvalidOperationException(Server.Value.SkipReason);

    private static (RedisContainer?, string?) Start()
    {
        // Nothing stops the container explicitly: xUnit v2 has no assembly-wide teardown, so
        // cleanup is left to the Testcontainers resource reaper, which removes it when this
        // process exits however it exits — including a debugger stop mid-run.
        RedisContainer container = new RedisBuilder(Image)

            // DEBUG PROTOCOL is the basis of the RESP3 type tests and the server refuses it unless
            // it was started with this — an immutable startup config, which is why it belongs here
            // and not in a CONFIG SET. `local` would not do: a port-mapped client reaches the
            // server from the Docker gateway address, not from 127.0.0.1.
            .WithCommand("redis-server", "--enable-debug-command", "yes")
            .Build();

        try
        {
            container.StartAsync().GetAwaiter().GetResult();
            return (container, null);
        }
        catch (Exception ex)
        {
            return (null, $"Could not start the {Image} test container: {ex.GetBaseException().Message}");
        }
    }
}

/// <summary>A <see cref="FactAttribute"/> that skips when the integration server is unreachable.</summary>
public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute() => Skip = RedisAvailability.SkipReason;
}

/// <summary>A <see cref="TheoryAttribute"/> that skips when the integration server is unreachable.</summary>
public sealed class RedisTheoryAttribute : TheoryAttribute
{
    public RedisTheoryAttribute() => Skip = RedisAvailability.SkipReason;
}

/// <summary>
/// A <see cref="FactAttribute"/> that also requires <c>redis-cli</c> on PATH, so a machine without
/// it reports a skip rather than a green test that compared nothing.
/// </summary>
public sealed class RedisCliFactAttribute : FactAttribute
{
    public RedisCliFactAttribute() => Skip = RedisAvailability.SkipReason ?? RedisCli.SkipReason;
}

/// <summary>A <see cref="TheoryAttribute"/> that also requires <c>redis-cli</c> on PATH.</summary>
public sealed class RedisCliTheoryAttribute : TheoryAttribute
{
    public RedisCliTheoryAttribute() => Skip = RedisAvailability.SkipReason ?? RedisCli.SkipReason;
}

/// <summary>
/// Marks an opt-in maintenance task rather than a test. It skips unless
/// <c>REDIREPL_REGENERATE_COMMANDS=1</c>, so a normal run never reports it as a passing test that
/// did nothing.
/// </summary>
public sealed class RegenerationFactAttribute : FactAttribute
{
    public RegenerationFactAttribute() =>
        Skip = Environment.GetEnvironmentVariable("REDIREPL_REGENERATE_COMMANDS") == "1"
            ? RedisAvailability.SkipReason
            : "Set REDIREPL_REGENERATE_COMMANDS=1 to regenerate the embedded command snapshot.";
}
