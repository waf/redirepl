using System.Net.Sockets;
using Redic.Protocol;

namespace Redic.Tests.Infrastructure;

/// <summary>
/// One-time probe of the integration-test server. Tests are skipped with a clear message rather
/// than failing when it is not running (DESIGN.md §12).
/// </summary>
public static class RedisAvailability
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 6379;

    private static readonly Lazy<string?> Probe = new(CheckServer, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Database used for integration tests; override with REDIC_TEST_DB.</summary>
    public static int Database =>
        int.TryParse(Environment.GetEnvironmentVariable("REDIC_TEST_DB"), out int db) ? db : 15;

    public static string Host => Environment.GetEnvironmentVariable("REDIC_TEST_HOST") ?? DefaultHost;

    public static int Port =>
        int.TryParse(Environment.GetEnvironmentVariable("REDIC_TEST_PORT"), out int port) ? port : DefaultPort;

    private static readonly Lazy<string?> DebugProbe = new(CheckDebugCommand, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Null when the server is usable, otherwise the reason to skip.</summary>
    public static string? SkipReason => Probe.Value;

    /// <summary>
    /// Null when <c>DEBUG PROTOCOL</c> is available, otherwise the reason to skip. The command is
    /// blocked unless the server was started with <c>enable-debug-command</c> set to
    /// <c>local</c> or <c>yes</c>, which is an immutable startup config.
    /// </summary>
    public static string? DebugSkipReason => DebugProbe.Value;

    private static string? CheckDebugCommand()
    {
        if (SkipReason is not null)
        {
            return SkipReason;
        }

        try
        {
            return Task.Run(async () =>
            {
                await using RespConnection connection = await RespConnection.ConnectAsync(
                    new ConnectionOptions { Host = Host, Port = Port, ConnectTimeout = 5 },
                    CancellationToken.None);

                RespValue reply = await connection.ExecuteToValueAsync(
                    [CommandArg.Text("DEBUG"), CommandArg.Text("PROTOCOL"), CommandArg.Text("string")],
                    CancellationToken.None);

                return reply.IsError
                    ? $"DEBUG PROTOCOL is disabled on {Host}:{Port} ({reply.Text.Split('.')[0]}). " +
                      "Set `enable-debug-command local` in redis.conf and restart the server."
                    : null;
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return $"Could not probe DEBUG PROTOCOL: {ex.GetBaseException().Message}";
        }
    }

    private static string? CheckServer()
    {
        try
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            if (!socket.ConnectAsync(Host, Port).Wait(TimeSpan.FromSeconds(2)))
            {
                return $"Redis at {Host}:{Port} did not accept a connection within 2s.";
            }

            return null;
        }
        catch (Exception ex)
        {
            return $"Redis at {Host}:{Port} is unreachable: {ex.GetBaseException().Message}";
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

/// <summary>A <see cref="FactAttribute"/> that also requires <c>DEBUG PROTOCOL</c> to be enabled.</summary>
public sealed class RedisDebugFactAttribute : FactAttribute
{
    public RedisDebugFactAttribute() => Skip = RedisAvailability.DebugSkipReason;
}

/// <summary>
/// Marks an opt-in maintenance task rather than a test. It skips unless
/// <c>REDIC_REGENERATE_COMMANDS=1</c>, so a normal run never reports it as a passing test that
/// did nothing.
/// </summary>
public sealed class RegenerationFactAttribute : FactAttribute
{
    public RegenerationFactAttribute() =>
        Skip = Environment.GetEnvironmentVariable("REDIC_REGENERATE_COMMANDS") == "1"
            ? RedisAvailability.SkipReason
            : "Set REDIC_REGENERATE_COMMANDS=1 to regenerate the embedded command snapshot.";
}

/// <summary>A <see cref="TheoryAttribute"/> that also requires <c>DEBUG PROTOCOL</c> to be enabled.</summary>
public sealed class RedisDebugTheoryAttribute : TheoryAttribute
{
    public RedisDebugTheoryAttribute() => Skip = RedisAvailability.DebugSkipReason;
}
