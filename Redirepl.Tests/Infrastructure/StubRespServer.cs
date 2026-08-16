using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Redirepl.Tests.Infrastructure;

/// <summary>
/// A minimal scriptable RESP3 server, for behaviour a real Redis will not produce on demand.
/// </summary>
/// <remarks>
/// Cluster redirects are the motivating case: the integration server is standalone with cluster
/// support disabled, so <c>MOVED</c> and <c>ASK</c> can only be exercised by a node that is willing
/// to send them. Two of these stand in for two cluster nodes.
/// </remarks>
public sealed class StubRespServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<IReadOnlyList<string>, string?> _handler;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _accepting;
    private readonly Lock _gate = new();
    private readonly List<string[]> _received = [];

    private StubRespServer(TcpListener listener, Func<IReadOnlyList<string>, string?> handler)
    {
        _listener = listener;
        _handler = handler;
        _accepting = AcceptLoopAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Every command received, in order, excluding the <c>HELLO</c> handshake.</summary>
    public IReadOnlyList<string[]> Received
    {
        get
        {
            lock (_gate)
            {
                return [.. _received];
            }
        }
    }

    /// <summary>The first word of each received command, which is what most assertions need.</summary>
    public IReadOnlyList<string> ReceivedNames => [.. Received.Select(c => c[0].ToUpperInvariant())];

    /// <param name="handler">
    /// Returns the raw RESP reply for a command, or null to fall through to <c>+OK</c>.
    /// </param>
    public static StubRespServer Start(Func<IReadOnlyList<string>, string?> handler)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new StubRespServer(listener, handler);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.UTF8);

                while (await ReadCommandAsync(reader) is { Count: > 0 } command)
                {
                    string reply;
                    if (string.Equals(command[0], "HELLO", StringComparison.OrdinalIgnoreCase))
                    {
                        reply = "%3\r\n$6\r\nserver\r\n$5\r\nredis\r\n$7\r\nversion\r\n" +
                                "$6\r\n8.10.0\r\n$5\r\nproto\r\n:3\r\n";
                    }
                    else
                    {
                        lock (_gate)
                        {
                            _received.Add([.. command]);
                        }

                        reply = _handler(command) ?? "+OK\r\n";
                    }

                    await stream.WriteAsync(Encoding.UTF8.GetBytes(reply), _shutdown.Token);
                    await stream.FlushAsync(_shutdown.Token);
                }
            }
            catch (Exception)
            {
                // A client that hangs up mid-command is normal here.
            }
        }
    }

    /// <summary>Reads one <c>*N</c> array of bulk strings — the only shape a client sends.</summary>
    private static async Task<List<string>?> ReadCommandAsync(StreamReader reader)
    {
        if (await reader.ReadLineAsync() is not { Length: > 1 } header || header[0] != '*' ||
            !int.TryParse(header[1..], out int count))
        {
            return null;
        }

        var args = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            if (await reader.ReadLineAsync() is not { Length: > 1 } || await reader.ReadLineAsync() is not { } value)
            {
                return null;
            }

            args.Add(value);
        }

        return args;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        _listener.Stop();

        try
        {
            await _accepting;
        }
        catch
        {
            // Teardown races are expected and uninteresting.
        }

        _shutdown.Dispose();
    }
}
