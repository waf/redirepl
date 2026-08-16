using Redirepl.Protocol;

namespace Redirepl.Tests.Infrastructure;

/// <summary>
/// Shared connection to the live test server. Every test class gets a unique key prefix and the
/// fixture removes only its own keys on teardown — never <c>FLUSHALL</c> (DESIGN.md §12).
/// </summary>
public sealed class RedisFixture : IAsyncLifetime
{
    private RespConnection? _connection;

    /// <summary>Unique per fixture instance, so concurrent runs cannot collide.</summary>
    public string Prefix { get; } = $"t:{Guid.NewGuid():N}:";

    public RespConnection Connection =>
        _connection ?? throw new InvalidOperationException("The fixture has no connection.");

    public static ConnectionOptions CreateOptions() => new()
    {
        Host = RedisAvailability.Host,
        Port = RedisAvailability.Port,
        Database = RedisAvailability.Database,
        ConnectTimeout = 5,
    };

    public string Key(string name) => Prefix + name;

    public async Task InitializeAsync()
    {
        if (RedisAvailability.SkipReason is not null)
        {
            return;
        }

        _connection = await RespConnection.ConnectAsync(CreateOptions(), CancellationToken.None);
    }

    public async Task<RespValue> ExecuteAsync(params string[] args)
    {
        CommandArg[] converted = [.. args.Select(CommandArg.Text)];
        return await Connection.ExecuteToValueAsync(converted, CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        if (_connection is null)
        {
            return;
        }

        try
        {
            await DeleteOwnKeysAsync();
        }
        finally
        {
            await _connection.DisposeAsync();
        }
    }

    private async Task DeleteOwnKeysAsync()
    {
        string cursor = "0";
        do
        {
            RespValue reply = await ExecuteAsync("SCAN", cursor, "MATCH", Prefix + "*", "COUNT", "500");
            if (reply.Items is not { Length: 2 })
            {
                return;
            }

            cursor = reply.Items[0].Text;
            RespValue[] keys = reply.Items[1].Items ?? [];
            if (keys.Length > 0)
            {
                string[] unlink = ["UNLINK", .. keys.Select(k => k.Text)];
                await ExecuteAsync(unlink);
            }
        }
        while (cursor != "0");
    }
}

[CollectionDefinition(Name)]
public sealed class RedisCollection : ICollectionFixture<RedisFixture>
{
    public const string Name = "redis";
}
